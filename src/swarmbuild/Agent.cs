using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Swarmbuild
{
    enum Op : byte { Ping = 0, Compile = 1, Toolchain = 2 }
    enum Status : byte { Ok = 0, NeedToolchain = 1, Error = 3 }

    sealed class UnitResult
    {
        public int ExitCode;
        public byte[] Output = new byte[0];
        public byte[] Obj;           // null when the compiler failed
        public string Where = "local";
    }

    sealed class AgentStatus
    {
        public string Name, Version;
        public int Cores, Slots, Busy;
    }

    /// <summary>Compiles one preprocessed translation unit; shared by helpers and by the local fallback.</summary>
    static class Unit
    {
        public static UnitResult Compile(string clExe, IList<string> args, string name, bool isC, byte[] source, string scratchRoot)
        {
            var dir = Path.Combine(scratchRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var file = Path.GetFileName(name);
                if (file.Length == 0 || file.StartsWith(".")) file = isC ? "unit.c" : "unit.cpp";
                var src = Path.Combine(dir, file);
                var obj = Path.Combine(dir, "unit.obj");
                File.WriteAllBytes(src, source);
                var all = new List<string> { "/nologo" };
                all.AddRange(args);
                all.Add("/c");
                all.Add((isC ? "/Tc" : "/Tp") + src);
                all.Add("/Fo" + obj);
                var r = Proc.RunCaptured(clExe, all, dir, dir);
                return new UnitResult
                {
                    ExitCode = r.ExitCode,
                    Output = StripNameLine(r.Output, file),
                    Obj = r.ExitCode == 0 && File.Exists(obj) ? File.ReadAllBytes(obj) : null,
                };
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        /// <summary>cl.exe echoes the source file name first; the wrapper already printed it while preprocessing.</summary>
        static byte[] StripNameLine(byte[] output, string file)
        {
            var head = Encoding.ASCII.GetBytes(file + "\r\n");
            if (output.Length < head.Length) return output;
            for (int i = 0; i < head.Length; i++) if (output[i] != head[i]) return output;
            return output.Skip(head.Length).ToArray();
        }
    }

    /// <summary>A helper: accepts authenticated compile jobs and runs them with a toolchain the client uploaded.</summary>
    sealed class AgentServer
    {
        readonly byte[] key;
        readonly int port;
        readonly string cacheDir;
        readonly SemaphoreSlim slots;
        readonly object uploadLock = new object();
        readonly HashSet<string> uploading = new HashSet<string>();
        TcpListener listener;
        volatile bool stopping;
        int busy;
        static readonly Regex HexId = new Regex("^[0-9a-f]{16,64}$");

        public int Slots { get; }
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public AgentServer(byte[] key, int port, int slots, string cacheDir = null)
        {
            this.key = key;
            this.port = port;
            Slots = slots > 0 ? slots : Environment.ProcessorCount;
            this.slots = new SemaphoreSlim(Slots);
            this.cacheDir = cacheDir ?? Path.Combine(Sb.UserDir, "agent");
        }

        public void Start()
        {
            Directory.CreateDirectory(Path.Combine(cacheDir, "toolchains"));
            var jobs = Path.Combine(cacheDir, "jobs");
            if (Directory.Exists(jobs)) try { Directory.Delete(jobs, true); } catch (IOException) { }
            Directory.CreateDirectory(jobs);
            listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            new Thread(AcceptLoop) { IsBackground = true, Name = "agent-accept" }.Start();
            Sb.Log($"agent {Sb.Version} listening on port {Port} with {Slots} slots, cache {cacheDir}");
        }

        public void Stop()
        {
            stopping = true;
            listener?.Stop();
        }

        void AcceptLoop()
        {
            while (!stopping)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch (SocketException) { if (stopping) return; continue; }
                catch (ObjectDisposedException) { return; }
                new Thread(() => Serve(client)) { IsBackground = true, Name = "agent-job" }.Start();
            }
        }

        void Serve(TcpClient client)
        {
            using (client)
            {
                var peer = client.Client.RemoteEndPoint?.ToString();
                try
                {
                    client.NoDelay = true;
                    var s = client.GetStream();
                    s.ReadTimeout = 300000;
                    s.WriteTimeout = 300000;
                    var agentNonce = Wire.RandomBytes(32);
                    Wire.WriteFrame(s, Wire.Build(w => { w.Write(Wire.Magic); w.Write(1); w.Write(agentNonce); }));
                    var frame = Wire.ReadFrame(s);
                    if (frame.Length < 32) throw new InvalidDataException("Short request.");
                    var clientNonce = frame.Take(32).ToArray();
                    var request = Wire.Open(key, agentNonce, clientNonce, 1, frame.Skip(32).ToArray());
                    byte[] reply;
                    try { reply = Handle(request); }
                    catch (Exception e) when (!(e is IOException))
                    {
                        Sb.Log($"job from {peer} failed: {e.Message}");
                        reply = Wire.Build(w => { w.Write((byte)Status.Error); w.Write(e.Message); });
                    }
                    Wire.WriteFrame(s, Wire.Seal(key, agentNonce, clientNonce, 2, reply));
                }
                catch (UnauthorizedAccessException) { Sb.Log($"rejected {peer}: wrong farm key"); }
                catch (Exception e) when (e is IOException || e is InvalidDataException || e is SocketException) { Sb.Log($"connection {peer}: {e.Message}"); }
            }
        }

        byte[] Handle(byte[] request)
        {
            using (var r = new BinaryReader(new MemoryStream(request), Encoding.UTF8))
            {
                switch ((Op)r.ReadByte())
                {
                    case Op.Ping:
                        return Wire.Build(w =>
                        {
                            w.Write((byte)Status.Ok); w.Write(Environment.MachineName); w.Write(Sb.Version);
                            w.Write(Environment.ProcessorCount); w.Write(Slots); w.Write(Volatile.Read(ref busy));
                        });
                    case Op.Compile: return Compile(r);
                    case Op.Toolchain: return ReceiveToolchain(r);
                    default: throw new InvalidDataException("Unknown request.");
                }
            }
        }

        string ToolchainDir(string id)
        {
            if (!HexId.IsMatch(id)) throw new InvalidDataException("Bad toolchain id.");
            return Path.Combine(cacheDir, "toolchains", id);
        }

        byte[] Compile(BinaryReader r)
        {
            var toolchain = ToolchainDir(r.ReadString());
            var args = Wire.ReadStrings(r);
            var name = r.ReadString();
            var isC = r.ReadBoolean();
            var source = Wire.Inflate(Wire.ReadBytes(r));
            if (!ToolchainReady(toolchain)) return new[] { (byte)Status.NeedToolchain };

            slots.Wait();
            Interlocked.Increment(ref busy);
            try
            {
                var u = Unit.Compile(Path.Combine(toolchain, "cl.exe"), args, name, isC, source, Path.Combine(cacheDir, "jobs"));
                Directory.SetLastWriteTimeUtc(toolchain, DateTime.UtcNow);
                return Wire.Build(w =>
                {
                    w.Write((byte)Status.Ok); w.Write(u.ExitCode); Wire.WriteBytes(w, u.Output);
                    Wire.WriteBytes(w, u.Obj == null ? new byte[0] : Wire.Deflate(u.Obj));
                });
            }
            finally
            {
                Interlocked.Decrement(ref busy);
                slots.Release();
            }
        }

        /// <summary>True when the toolchain is there. Otherwise the first caller is told to upload it and the others wait for that upload.</summary>
        bool ToolchainReady(string dir)
        {
            lock (uploadLock)
            {
                var deadline = DateTime.UtcNow.AddMinutes(3);
                while (uploading.Contains(dir) && DateTime.UtcNow < deadline)
                    Monitor.Wait(uploadLock, TimeSpan.FromSeconds(1));
                if (File.Exists(Path.Combine(dir, "cl.exe"))) return true;
                uploading.Add(dir);
                return false;
            }
        }

        byte[] ReceiveToolchain(BinaryReader r)
        {
            var dir = ToolchainDir(r.ReadString());
            try
            {
                if (File.Exists(Path.Combine(dir, "cl.exe"))) return new[] { (byte)Status.Ok };
                var temp = dir + ".tmp-" + Guid.NewGuid().ToString("N");
                using (var pr = new BinaryReader(new MemoryStream(Wire.Inflate(Wire.ReadBytes(r))), Encoding.UTF8))
                {
                    int count = pr.ReadInt32();
                    for (int i = 0; i < count; i++)
                    {
                        var rel = pr.ReadString();
                        var data = Wire.ReadBytes(pr);
                        if (Path.IsPathRooted(rel) || rel.Split('\\', '/').Any(part => part == ".." || part.Length == 0))
                            throw new InvalidDataException($"Bad toolchain path '{rel}'.");
                        var path = Path.Combine(temp, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        File.WriteAllBytes(path, data);
                    }
                }
                try { Directory.Move(temp, dir); }
                catch (IOException) { Directory.Delete(temp, true); } // another upload won the race
                Sb.Log($"toolchain {Path.GetFileName(dir)} received");
                PruneToolchains(Path.GetDirectoryName(dir), keep: 4);
                return new[] { (byte)Status.Ok };
            }
            finally
            {
                lock (uploadLock) { uploading.Remove(dir); Monitor.PulseAll(uploadLock); }
            }
        }

        static void PruneToolchains(string root, int keep)
        {
            // Least recently used toolchains go first (compiles touch their folder).
            foreach (var old in new DirectoryInfo(root).GetDirectories().OrderByDescending(d => d.LastWriteTimeUtc).Skip(keep))
                try { old.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    sealed class AgentService : ServiceBase
    {
        readonly int port, slots;
        AgentServer server;

        public AgentService(int port, int slots)
        {
            ServiceName = "Swarmbuild";
            this.port = port;
            this.slots = slots;
        }

        protected override void OnStart(string[] args)
        {
            server = new AgentServer(Sb.LoadKey(), port, slots);
            server.Start();
        }

        protected override void OnStop() => server?.Stop();
    }

    static class AgentClient
    {
        const int ConnectTimeoutMs = 3000;

        static byte[] Call(string endpoint, byte[] key, byte[] request, int ioTimeoutMs)
        {
            Sb.ParseEndpoint(endpoint, out var host, out var port);
            using (var client = Sb.Connect(host, port, ConnectTimeoutMs))
            {
                var s = client.GetStream();
                s.ReadTimeout = ioTimeoutMs;
                s.WriteTimeout = ioTimeoutMs;
                byte[] agentNonce;
                using (var r = new BinaryReader(new MemoryStream(Wire.ReadFrame(s))))
                {
                    if (!r.ReadBytes(4).SequenceEqual(Wire.Magic)) throw new InvalidDataException($"{endpoint} is not a Swarmbuild agent.");
                    int protocol = r.ReadInt32();
                    if (protocol != 1) throw new InvalidDataException($"{endpoint} speaks protocol {protocol}; update it.");
                    agentNonce = r.ReadBytes(32);
                }
                var clientNonce = Wire.RandomBytes(32);
                Wire.WriteFrame(s, clientNonce.Concat(Wire.Seal(key, agentNonce, clientNonce, 1, request)).ToArray());
                return Wire.Open(key, agentNonce, clientNonce, 2, Wire.ReadFrame(s));
            }
        }

        static Exception Failure(BinaryReader r, string endpoint) => new InvalidOperationException($"{endpoint}: {r.ReadString()}");

        public static AgentStatus Ping(string endpoint, byte[] key)
        {
            var reply = Call(endpoint, key, new[] { (byte)Op.Ping }, 5000);
            using (var r = new BinaryReader(new MemoryStream(reply), Encoding.UTF8))
            {
                if ((Status)r.ReadByte() != Status.Ok) throw Failure(r, endpoint);
                return new AgentStatus { Name = r.ReadString(), Version = r.ReadString(), Cores = r.ReadInt32(), Slots = r.ReadInt32(), Busy = r.ReadInt32() };
            }
        }

        public static UnitResult Compile(string endpoint, byte[] key, Toolchain toolchain, IList<string> args, string name, bool isC, byte[] source)
        {
            var request = Wire.Build(w =>
            {
                w.Write((byte)Op.Compile); w.Write(toolchain.Id); Wire.WriteStrings(w, args);
                w.Write(name); w.Write(isC); Wire.WriteBytes(w, Wire.Deflate(source));
            });
            for (int attempt = 0; ; attempt++)
            {
                var reply = Call(endpoint, key, request, 30 * 60000);
                using (var r = new BinaryReader(new MemoryStream(reply), Encoding.UTF8))
                {
                    var status = (Status)r.ReadByte();
                    if (status == Status.Ok)
                    {
                        var u = new UnitResult { ExitCode = r.ReadInt32(), Output = Wire.ReadBytes(r) };
                        var obj = Wire.ReadBytes(r);
                        u.Obj = obj.Length > 0 ? Wire.Inflate(obj) : null;
                        return u;
                    }
                    if (status != Status.NeedToolchain || attempt > 0) throw Failure(r, endpoint);
                }
                var upload = Wire.Build(w => { w.Write((byte)Op.Toolchain); w.Write(toolchain.Id); Wire.WriteBytes(w, toolchain.Pack()); });
                using (var r = new BinaryReader(new MemoryStream(Call(endpoint, key, upload, 10 * 60000)), Encoding.UTF8))
                    if ((Status)r.ReadByte() != Status.Ok) throw Failure(r, endpoint);
            }
        }
    }
}
