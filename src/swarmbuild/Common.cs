using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Swarmbuild
{
    static class Sb
    {
        public static readonly string Version = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
        public const int AgentPort = 31800;
        public const int CoordinatorPort = 31801;
        public const string UpdateFeed = "https://sunlayggx.github.io/swarmbuild/latest.json";
        public const string Website = "https://sunlayggx.github.io/swarmbuild/";

        /// <summary>Machine-wide data: the farm key, written by the installer (readable by local users, writable by admins).</summary>
        public static string MachineDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Swarmbuild");
        public static string MachineKeyPath => Path.Combine(MachineDir, "farm.key");
        /// <summary>Per-account data: toolchain cache, logs, coordinator settings (LocalService has its own profile).</summary>
        public static string UserDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Swarmbuild");
        /// <summary>Farm key of a "for me only" install; it wins over the machine key for this account.</summary>
        public static string UserKeyPath => Path.Combine(UserDir, "farm.key");
        public static string KeyPath => File.Exists(UserKeyPath) ? UserKeyPath : MachineKeyPath;
        /// <summary>Folder of the running exe: the install folder, or its msbuild\ subfolder for the cl.exe stand-in.</summary>
        public static string SelfDir => Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        public static bool IsClStandIn => string.Equals(Path.GetFileName(Assembly.GetExecutingAssembly().Location), "cl.exe", StringComparison.OrdinalIgnoreCase);
        public static string InstallDir => IsClStandIn ? Path.GetDirectoryName(SelfDir) : SelfDir;

        public static byte[] LoadKey()
        {
            var path = KeyPath;
            if (!File.Exists(path))
                throw new InvalidOperationException($"No farm key at {UserKeyPath} or {MachineKeyPath}. Run 'swarmbuild key --generate' or reinstall.");
            var text = File.ReadAllText(path).Trim();
            if (text.Length < 16) throw new InvalidOperationException($"The farm key in {path} is shorter than 16 characters.");
            return Encoding.UTF8.GetBytes(text);
        }

        public static string NewKey()
        {
            var bytes = new byte[24];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_');
        }

        static readonly object logLock = new object();
        public static bool LogToConsole;

        public static void Log(string message)
        {
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
            lock (logLock)
            {
                if (LogToConsole) Console.Error.WriteLine(line);
                try
                {
                    Directory.CreateDirectory(UserDir);
                    var path = Path.Combine(UserDir, "swarmbuild.log");
                    if (File.Exists(path) && new FileInfo(path).Length > 4 << 20) File.Delete(path);
                    File.AppendAllText(path, line + Environment.NewLine);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        /// <summary>"host" or "host:port" (IPv4 or name).</summary>
        public static void ParseEndpoint(string endpoint, out string host, out int port)
        {
            host = endpoint.Trim();
            port = AgentPort;
            int colon = host.LastIndexOf(':');
            if (colon > 0)
            {
                if (!int.TryParse(host.Substring(colon + 1), out port) || port <= 0 || port > 65535)
                    throw new FormatException($"Bad port in '{endpoint}'.");
                host = host.Substring(0, colon);
            }
            if (host.Length == 0 || host.Any(c => !(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_')))
                throw new FormatException($"Bad host name '{endpoint}'.");
        }

        public static string NormalizeEndpoint(string endpoint)
        {
            ParseEndpoint(endpoint, out var host, out var port);
            return port == AgentPort ? host : $"{host}:{port}";
        }

        public static TcpClient Connect(string host, int port, int timeoutMs)
        {
            var client = new TcpClient { NoDelay = true };
            try
            {
                var connect = client.ConnectAsync(host, port);
                if (!connect.Wait(timeoutMs)) throw new TimeoutException($"{host}:{port} did not answer within {timeoutMs} ms.");
                return client;
            }
            catch (AggregateException e)
            {
                client.Dispose();
                throw e.InnerException ?? e;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }

    /// <summary>Length-prefixed frames, HMAC-SHA256 authentication, deflate.</summary>
    static class Wire
    {
        public const int MaxFrame = 1 << 30;
        public static readonly byte[] Magic = Encoding.ASCII.GetBytes("SWB1");

        public static void WriteFrame(Stream s, byte[] payload)
        {
            s.Write(BitConverter.GetBytes(payload.Length), 0, 4);
            s.Write(payload, 0, payload.Length);
            s.Flush();
        }

        public static byte[] ReadFrame(Stream s)
        {
            int length = BitConverter.ToInt32(ReadExact(s, 4), 0);
            if (length < 0 || length > MaxFrame) throw new IOException($"Bad frame length {length}.");
            return ReadExact(s, length);
        }

        static byte[] ReadExact(Stream s, int count)
        {
            var buffer = new byte[count];
            for (int done = 0; done < count;)
            {
                int n = s.Read(buffer, done, count - done);
                if (n <= 0) throw new EndOfStreamException("Connection closed.");
                done += n;
            }
            return buffer;
        }

        public static byte[] RandomBytes(int count)
        {
            var bytes = new byte[count];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return bytes;
        }

        /// <summary>MAC over both nonces, the direction and the payload: no replay, no reflection, no tampering.</summary>
        public static byte[] Mac(byte[] key, byte[] agentNonce, byte[] clientNonce, byte direction, byte[] payload)
        {
            using (var h = new HMACSHA256(key))
            {
                h.TransformBlock(agentNonce, 0, agentNonce.Length, null, 0);
                h.TransformBlock(clientNonce, 0, clientNonce.Length, null, 0);
                h.TransformBlock(new[] { direction }, 0, 1, null, 0);
                h.TransformFinalBlock(payload, 0, payload.Length);
                return h.Hash;
            }
        }

        public static byte[] Seal(byte[] key, byte[] agentNonce, byte[] clientNonce, byte direction, byte[] payload)
        {
            var mac = Mac(key, agentNonce, clientNonce, direction, payload);
            var sealedBytes = new byte[payload.Length + mac.Length];
            Buffer.BlockCopy(payload, 0, sealedBytes, 0, payload.Length);
            Buffer.BlockCopy(mac, 0, sealedBytes, payload.Length, mac.Length);
            return sealedBytes;
        }

        public static byte[] Open(byte[] key, byte[] agentNonce, byte[] clientNonce, byte direction, byte[] sealedBytes)
        {
            if (sealedBytes.Length < 32) throw new InvalidDataException("Message too short.");
            var payload = new byte[sealedBytes.Length - 32];
            Buffer.BlockCopy(sealedBytes, 0, payload, 0, payload.Length);
            var expected = Mac(key, agentNonce, clientNonce, direction, payload);
            int diff = 0;
            for (int i = 0; i < 32; i++) diff |= expected[i] ^ sealedBytes[payload.Length + i];
            if (diff != 0) throw new UnauthorizedAccessException("Authentication failed: the farm keys differ.");
            return payload;
        }

        public static byte[] Deflate(byte[] data)
        {
            using (var ms = new MemoryStream())
            {
                using (var z = new DeflateStream(ms, CompressionLevel.Fastest, true)) z.Write(data, 0, data.Length);
                return ms.ToArray();
            }
        }

        public static byte[] Inflate(byte[] data)
        {
            using (var z = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress))
            using (var ms = new MemoryStream())
            {
                z.CopyTo(ms);
                return ms.ToArray();
            }
        }

        public static void WriteBytes(BinaryWriter w, byte[] b) { w.Write(b.Length); w.Write(b); }

        public static byte[] ReadBytes(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0 || n > MaxFrame) throw new InvalidDataException("Bad byte array length.");
            return r.ReadBytes(n);
        }

        public static void WriteStrings(BinaryWriter w, IList<string> list) { w.Write(list.Count); foreach (var s in list) w.Write(s); }

        public static List<string> ReadStrings(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0 || n > 100000) throw new InvalidDataException("Bad list length.");
            var list = new List<string>(n);
            for (int i = 0; i < n; i++) list.Add(r.ReadString());
            return list;
        }

        public static byte[] Build(Action<BinaryWriter> write)
        {
            using (var ms = new MemoryStream())
            {
                using (var w = new BinaryWriter(ms, Encoding.UTF8, true)) write(w);
                return ms.ToArray();
            }
        }
    }

    sealed class ProcResult
    {
        public int ExitCode;
        public byte[] Output;
    }

    static class Proc
    {
        /// <summary>Windows command-line quoting (the CRT / CommandLineToArgvW rules).</summary>
        public static string Quote(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
            var sb = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') sb.Append('\\', slashes * 2 + 1);
                else sb.Append('\\', slashes);
                slashes = 0;
                sb.Append(c);
            }
            sb.Append('\\', slashes * 2).Append('"');
            return sb.ToString();
        }

        public static string Join(IEnumerable<string> args) => string.Join(" ", args.Select(Quote));

        [DllImport("shell32.dll", SetLastError = true)]
        static extern IntPtr CommandLineToArgvW([MarshalAs(UnmanagedType.LPWStr)] string cmdLine, out int numArgs);

        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr mem);

        public static List<string> Split(string commandLine)
        {
            // The first token follows program-name rules: give it a dummy one.
            var ptr = CommandLineToArgvW("x " + commandLine, out int count);
            if (ptr == IntPtr.Zero) throw new FormatException("Cannot parse command line.");
            try
            {
                var list = new List<string>();
                for (int i = 1; i < count; i++) list.Add(Marshal.PtrToStringUni(Marshal.ReadIntPtr(ptr, i * IntPtr.Size)));
                return list;
            }
            finally { LocalFree(ptr); }
        }

        /// <summary>Runs a compiler-like tool through a UTF-16 response file and captures stdout then stderr as bytes.</summary>
        public static ProcResult RunCaptured(string exe, IList<string> args, string workDir, string tempDir)
        {
            string rsp = Path.Combine(tempDir, "sb-" + Guid.NewGuid().ToString("N") + ".rsp");
            File.WriteAllText(rsp, Join(args), new UnicodeEncoding(false, true));
            try
            {
                var psi = new ProcessStartInfo(exe, "@" + Quote(rsp))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = workDir,
                };
                // MSBuild hands cl.exe a pipe through VS_UNICODE_OUTPUT; our children must print to us instead.
                psi.EnvironmentVariables.Remove("VS_UNICODE_OUTPUT");
                psi.EnvironmentVariables["TMP"] = tempDir;
                psi.EnvironmentVariables["TEMP"] = tempDir;
                using (var p = Process.Start(psi))
                using (var output = new MemoryStream())
                using (var error = new MemoryStream())
                {
                    var errorCopy = p.StandardError.BaseStream.CopyToAsync(error);
                    p.StandardOutput.BaseStream.CopyTo(output);
                    errorCopy.Wait();
                    p.WaitForExit();
                    output.Write(error.GetBuffer(), 0, (int)error.Length);
                    return new ProcResult { ExitCode = p.ExitCode, Output = output.ToArray() };
                }
            }
            finally
            {
                try { File.Delete(rsp); } catch (IOException) { }
            }
        }

        /// <summary>Runs a program on our own console handles; returns its exit code.</summary>
        public static int RunInherited(string exe, IEnumerable<string> args)
        {
            var psi = new ProcessStartInfo(exe, Join(args)) { UseShellExecute = false };
            using (var p = Process.Start(psi))
            {
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        public static string FindOnPath(string file, string skipDir = null)
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                if (dir.Trim().Length == 0) continue;
                try
                {
                    var full = Path.Combine(dir.Trim().Trim('"'), file);
                    if (skipDir != null && string.Equals(Path.GetFullPath(Path.GetDirectoryName(full)).TrimEnd('\\'), skipDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (File.Exists(full)) return full;
                }
                catch (ArgumentException) { }
            }
            return null;
        }
    }

    /// <summary>Locates Visual Studio tools through vswhere.</summary>
    static class VisualStudio
    {
        static string VsWhere(string arguments)
        {
            var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft Visual Studio\Installer\vswhere.exe");
            if (!File.Exists(exe)) return null;
            var psi = new ProcessStartInfo(exe, arguments) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
            using (var p = Process.Start(psi))
            {
                var text = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                return text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            }
        }

        public static string FindMsBuild() =>
            Environment.GetEnvironmentVariable("SWARMBUILD_MSBUILD") ?? VsWhere(@"-latest -products * -requires Microsoft.Component.MSBuild -find MSBuild\**\Bin\amd64\MSBuild.exe");

        public static string FindCl()
        {
            var vs = VsWhere("-latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath");
            if (vs == null) return null;
            var versionFile = Path.Combine(vs, @"VC\Auxiliary\Build\Microsoft.VCToolsVersion.default.txt");
            if (!File.Exists(versionFile)) return null;
            var cl = Path.Combine(vs, @"VC\Tools\MSVC", File.ReadAllText(versionFile).Trim(), @"bin\Hostx64\x64\cl.exe");
            return File.Exists(cl) ? cl : null;
        }
    }
}
