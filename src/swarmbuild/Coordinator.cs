using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Swarmbuild
{
    sealed class AgentInfo
    {
        public string Endpoint;
        public string Name;
        public string Version = "";
        public string Error = "";
        public bool Online;
        public int Cores, Slots, Assigned, Done, Failed;
        public int PingFailures;
        public List<bool> Lanes = new List<bool>();
    }

    sealed class JobRecord
    {
        public long Id;
        public string File, Where;
        public int Lane;
        public DateTime Start;
        public DateTime? End;
        public string Status = "running"; // running, ok, warn, fail, neterr, lost
    }

    /// <summary>
    /// Runs in the user's session (monitor tray app, or 'swarmbuild coordinator'). Compiler wrappers ask it for a slot on
    /// 127.0.0.1; it hands out helper slots first, then local ones, and keeps the job history the monitor draws.
    /// </summary>
    sealed class Coordinator
    {
        public readonly object Lock = new object();
        public readonly List<AgentInfo> Agents = new List<AgentInfo>();
        public readonly List<JobRecord> Jobs = new List<JobRecord>();
        public readonly List<bool> LocalLanes = new List<bool>();
        public int LocalSlots, LocalDone, LocalFailed, Queued;
        public string KeyError;
        public event Action Changed;

        readonly string settingsPath = Path.Combine(Sb.UserDir, "coordinator.ini");
        TcpListener listener;
        byte[] key;
        long nextJob;
        volatile bool stopping;

        public void Start()
        {
            Load();
            try { key = Sb.LoadKey(); } catch (InvalidOperationException e) { KeyError = e.Message; }
            listener = new TcpListener(IPAddress.Loopback, Sb.CoordinatorPort);
            listener.Start();
            new Thread(AcceptLoop) { IsBackground = true, Name = "coordinator" }.Start();
            new Thread(PingLoop) { IsBackground = true, Name = "pinger" }.Start();
            Sb.Log($"coordinator {Sb.Version} on 127.0.0.1:{Sb.CoordinatorPort}, {Agents.Count} helpers, {LocalSlots} local slots");
        }

        public void Stop()
        {
            stopping = true;
            listener?.Stop();
        }

        void Notify() => Changed?.Invoke();

        void Load()
        {
            LocalSlots = Math.Max(1, Environment.ProcessorCount / 2);
            if (!File.Exists(settingsPath)) return;
            foreach (var line in File.ReadAllLines(settingsPath))
            {
                var kv = line.Split(new[] { '=' }, 2);
                if (kv.Length != 2) continue;
                if (kv[0] == "local_slots" && int.TryParse(kv[1], out var n)) LocalSlots = Math.Max(0, n);
                if (kv[0] == "agent") try { AddAgent(kv[1], save: false); } catch (FormatException) { }
            }
        }

        void Save()
        {
            Directory.CreateDirectory(Sb.UserDir);
            var lines = new List<string> { "local_slots=" + LocalSlots };
            lines.AddRange(Agents.Select(a => "agent=" + a.Endpoint));
            File.WriteAllLines(settingsPath, lines);
        }

        public void AddAgent(string endpoint, bool save = true)
        {
            endpoint = Sb.NormalizeEndpoint(endpoint);
            lock (Lock)
            {
                if (Agents.Any(a => string.Equals(a.Endpoint, endpoint, StringComparison.OrdinalIgnoreCase))) return;
                Agents.Add(new AgentInfo { Endpoint = endpoint, Name = endpoint, Error = "not contacted yet" });
                if (save) Save();
            }
            if (save) { Notify(); ThreadPool.QueueUserWorkItem(_ => PingAll()); }
        }

        public void RemoveAgent(string endpoint)
        {
            lock (Lock)
            {
                Agents.RemoveAll(a => string.Equals(a.Endpoint, endpoint, StringComparison.OrdinalIgnoreCase));
                Save();
                Monitor.PulseAll(Lock);
            }
            Notify();
        }

        public void SetLocalSlots(int n)
        {
            lock (Lock) { LocalSlots = Math.Max(0, n); Save(); Monitor.PulseAll(Lock); }
            Notify();
        }

        public void ClearHistory()
        {
            lock (Lock) Jobs.RemoveAll(j => j.End != null);
            Notify();
        }

        void PingLoop()
        {
            while (!stopping)
            {
                PingAll();
                Thread.Sleep(3000);
            }
        }

        void PingAll()
        {
            List<AgentInfo> agents;
            lock (Lock) agents = Agents.ToList();
            var threads = agents.Select(a => new Thread(() => PingOne(a)) { IsBackground = true }).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
            Notify();
        }

        void PingOne(AgentInfo a)
        {
            try
            {
                if (key == null) throw new InvalidOperationException(KeyError);
                var st = AgentClient.Ping(a.Endpoint, key);
                lock (Lock)
                {
                    a.Name = st.Name; a.Version = st.Version; a.Cores = st.Cores; a.Slots = st.Slots; a.Error = ""; a.PingFailures = 0;
                    if (!a.Online) { a.Online = true; Monitor.PulseAll(Lock); }
                }
            }
            catch (Exception e)
            {
                // A helper busy compiling can answer late: only three misses in a row (about 10 s) take it offline.
                lock (Lock) { a.Error = e.Message; if (++a.PingFailures >= 3) a.Online = false; }
            }
        }

        static int TakeLane(List<bool> lanes, int max)
        {
            int i = lanes.IndexOf(false);
            if (i < 0)
            {
                if (max >= 0 && lanes.Count >= max) return -1;
                lanes.Add(false);
                i = lanes.Count - 1;
            }
            lanes[i] = true;
            return i;
        }

        /// <summary>Blocks until a slot is free: a helper with the most free slots first, then the local machine.</summary>
        JobRecord Acquire(string file, out AgentInfo agent)
        {
            lock (Lock)
            {
                Queued++;
                try
                {
                    while (!stopping)
                    {
                        agent = Agents.Where(a => a.Online && a.Assigned < a.Slots).OrderByDescending(a => a.Slots - a.Assigned).FirstOrDefault();
                        int lane;
                        if (agent != null)
                        {
                            while (agent.Lanes.Count < agent.Slots) agent.Lanes.Add(false);
                            lane = TakeLane(agent.Lanes, agent.Slots);
                            agent.Assigned++;
                        }
                        else
                        {
                            // With no helper online the local machine takes everything (Ninja/MSBuild bound the parallelism).
                            bool anyOnline = Agents.Any(a => a.Online);
                            lane = TakeLane(LocalLanes, anyOnline ? LocalSlots : -1);
                            if (lane < 0) { Monitor.Wait(Lock, 1000); continue; }
                        }
                        var job = new JobRecord { Id = ++nextJob, File = file, Where = agent?.Name ?? "local", Lane = lane, Start = DateTime.Now };
                        Jobs.Add(job);
                        if (Jobs.Count > 5000) Jobs.RemoveAll(j => j.End != null && j.Id < job.Id - 4000);
                        return job;
                    }
                    agent = null;
                    return null;
                }
                finally { Queued--; }
            }
        }

        void Release(JobRecord job, AgentInfo agent, string status)
        {
            lock (Lock)
            {
                job.End = DateTime.Now;
                job.Status = status;
                bool ok = status == "ok" || status == "warn";
                if (agent != null)
                {
                    agent.Assigned--;
                    if (job.Lane < agent.Lanes.Count) agent.Lanes[job.Lane] = false;
                    if (ok) { agent.Done++; agent.PingFailures = 0; }
                    if (status == "fail") agent.Failed++;
                    if (status == "neterr") { agent.Online = false; agent.Error = "a job failed to reach it"; }
                }
                else
                {
                    if (job.Lane < LocalLanes.Count) LocalLanes[job.Lane] = false;
                    if (ok) LocalDone++;
                    if (status == "fail") LocalFailed++;
                }
                Monitor.PulseAll(Lock);
            }
            Notify();
        }

        void AcceptLoop()
        {
            while (!stopping)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch (SocketException) { if (stopping) return; continue; }
                catch (ObjectDisposedException) { return; }
                new Thread(() => Serve(client)) { IsBackground = true, Name = "coordinator-client" }.Start();
            }
        }

        public event Action ShowRequested;

        void Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var s = client.GetStream();
                    var r = new StreamReader(s, new UTF8Encoding(false));
                    var w = new StreamWriter(s, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                    var line = r.ReadLine() ?? "";
                    var verb = line.Split(' ')[0];
                    var arg = line.Length > verb.Length ? line.Substring(verb.Length + 1) : "";
                    switch (verb)
                    {
                        case "ACQUIRE":
                            var job = Acquire(arg, out var agent);
                            if (job == null) return;
                            Notify();
                            var status = "lost";
                            try
                            {
                                w.WriteLine(agent != null ? $"REMOTE {agent.Endpoint} {agent.Name}" : "LOCAL");
                                var done = r.ReadLine();
                                if (done != null && done.StartsWith("DONE ")) status = done.Substring(5);
                                w.WriteLine("OK");
                            }
                            catch (IOException) { }
                            finally { Release(job, agent, status); }
                            return;
                        case "STATUS":
                            foreach (var l in StatusLines()) w.WriteLine(l);
                            return;
                        case "ADD": AddAgent(arg); w.WriteLine("OK"); return;
                        case "REMOVE": RemoveAgent(Sb.NormalizeEndpoint(arg)); w.WriteLine("OK"); return;
                        case "SLOTS": SetLocalSlots(int.Parse(arg)); w.WriteLine("OK"); return;
                        case "SHOW": ShowRequested?.Invoke(); w.WriteLine("OK"); return;
                        default: w.WriteLine("ERR unknown command"); return;
                    }
                }
                catch (Exception e) when (e is IOException || e is FormatException)
                {
                    try { new StreamWriter(client.GetStream()) { AutoFlush = true }.WriteLine("ERR " + e.Message); } catch (Exception) { }
                }
            }
        }

        public List<string> StatusLines()
        {
            lock (Lock)
            {
                var lines = Agents.Select(a =>
                    $"agent\t{a.Endpoint}\t{(a.Online ? "online" : "offline")}\t{a.Name}\t{a.Cores}\t{a.Slots}\t{a.Assigned}\t{a.Done}\t{a.Failed}\t{a.Version}\t{a.Error}").ToList();
                lines.Add($"local\t{LocalSlots}\t{LocalLanes.Count(b => b)}\t{LocalDone}\t{LocalFailed}\t{Queued}");
                if (KeyError != null) lines.Add("keyerror\t" + KeyError);
                return lines;
            }
        }

        // ---- client side -------------------------------------------------------------------------------------------

        public static TcpClient ConnectLocal(bool autoStart)
        {
            try { return Sb.Connect("127.0.0.1", Sb.CoordinatorPort, 500); }
            catch (Exception e) when (e is SocketException || e is TimeoutException) { if (!autoStart) return null; }

            // One wrapper starts the monitor (tray) for everybody; the others wait on the same mutex.
            using (var mutex = new Mutex(false, @"Local\SwarmbuildCoordinatorStart"))
            {
                try { mutex.WaitOne(20000); } catch (AbandonedMutexException) { }
                try
                {
                    try { return Sb.Connect("127.0.0.1", Sb.CoordinatorPort, 500); }
                    catch (Exception e) when (e is SocketException || e is TimeoutException) { }
                    var monitor = Path.Combine(Sb.InstallDir, "SwarmbuildMonitor.exe");
                    // Shell execute: the long-lived coordinator must not inherit our handles, or it keeps the caller's
                    // output pipe open and MSBuild / scripts reading our output wait until it exits.
                    var psi = File.Exists(monitor)
                        ? new ProcessStartInfo(monitor, "--tray") { UseShellExecute = true }
                        : new ProcessStartInfo(Path.Combine(Sb.InstallDir, "swarmbuild.exe"), "coordinator") { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden };
                    Process.Start(psi)?.Dispose();
                    for (int i = 0; i < 40; i++)
                    {
                        Thread.Sleep(250);
                        try { return Sb.Connect("127.0.0.1", Sb.CoordinatorPort, 500); }
                        catch (Exception e) when (e is SocketException || e is TimeoutException) { }
                    }
                    return null;
                }
                finally { mutex.ReleaseMutex(); }
            }
        }

        /// <summary>Sends one command to the running coordinator and returns its reply lines.</summary>
        public static List<string> Command(string line, bool autoStart = true)
        {
            using (var client = ConnectLocal(autoStart))
            {
                if (client == null) throw new IOException("The Swarmbuild coordinator is not running and could not be started.");
                var s = client.GetStream();
                var w = new StreamWriter(s, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                w.WriteLine(line);
                var r = new StreamReader(s, new UTF8Encoding(false));
                var lines = new List<string>();
                for (string l; (l = r.ReadLine()) != null;) lines.Add(l);
                return lines;
            }
        }
    }
}
