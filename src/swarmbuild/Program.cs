using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Threading;

namespace Swarmbuild
{
    static class Program
    {
        const string Usage = @"Swarmbuild {0} - distributed C/C++ compilation for MSVC

Build:
  swarmbuild build <solution|project> [msbuild options]   MSBuild build, compiles go to the farm
  swarmbuild <path\to\cl.exe> <cl options>                 compiler launcher (CMake: CMAKE_CXX_COMPILER_LAUNCHER)
  swarmbuild <cl options> | @file.rsp                      cl.exe stand-in (MSBuild CLToolExe); real cl.exe from PATH

Farm:
  swarmbuild status                       helpers, slots and counters
  swarmbuild agents add|remove <host[:port]>
  swarmbuild slots <n>                    compile slots on this machine (used after the helpers' slots)
  swarmbuild monitor                      open the build monitor

Machine:
  swarmbuild agent [--port N] [--slots N] run a helper in this console (the installer can run it as a service)
  swarmbuild coordinator                  run the scheduler without the monitor window
  swarmbuild key [--generate [--user]]    print the farm key (--generate: create one for the machine, admin,
                                          or with --user for this account only)
  swarmbuild selftest | version";

        [STAThread]
        static int Main(string[] args)
        {
            try { return Run(args); }
            catch (Exception e) when (e is IOException || e is InvalidOperationException || e is FormatException || e is UnauthorizedAccessException || e is System.Net.Sockets.SocketException)
            {
                Console.Error.WriteLine("swarmbuild: " + e.Message);
                return 1;
            }
        }

        static int Run(string[] args)
        {
            if (args.Length == 0 || args[0] == "help" || args[0] == "--help" || args[0] == "-h" || args[0] == "/?")
            {
                Console.WriteLine(Usage, Sb.Version);
                return 0;
            }
            var first = args[0];
            var rest = args.Skip(1).ToList();

            // Compiler launcher: swarmbuild C:\...\cl.exe /c ...
            if (string.Equals(Path.GetFileName(first), "cl.exe", StringComparison.OrdinalIgnoreCase) || string.Equals(first, "cl", StringComparison.OrdinalIgnoreCase))
                return Wrapper.Run(File.Exists(first) ? first : Proc.FindOnPath("cl.exe", Sb.SelfDir), rest);
            // cl.exe stand-in (MSBuild CLToolPath=<install>\msbuild): the real compiler comes from PATH, which MSBuild sets to the toolset.
            if (Sb.IsClStandIn || first.StartsWith("@") || first.StartsWith("/") || first.StartsWith("-"))
                return Wrapper.Run(Environment.GetEnvironmentVariable("SWARMBUILD_CL") ?? Proc.FindOnPath("cl.exe", Sb.SelfDir), args);

            switch (first)
            {
                case "version": Console.WriteLine(Sb.Version); return 0;
                case "selftest": return SelfTest.Run();
                case "build": return Build(rest);
                case "status": return Status();
                case "agents":
                    if (rest.Count == 0) return Status();
                    if (rest.Count == 2 && (rest[0] == "add" || rest[0] == "remove"))
                    {
                        Sb.NormalizeEndpoint(rest[1]);
                        Expect(Coordinator.Command((rest[0] == "add" ? "ADD " : "REMOVE ") + rest[1]));
                        return 0;
                    }
                    break;
                case "slots":
                    if (rest.Count == 1 && int.TryParse(rest[0], out var n) && n >= 0) { Expect(Coordinator.Command("SLOTS " + n)); return 0; }
                    break;
                case "monitor": return MonitorApp.Run(rest.ToArray());
                case "agent": return Agent(rest);
                case "coordinator":
                    var c = new Coordinator();
                    Sb.LogToConsole = true;
                    c.Start();
                    Thread.Sleep(Timeout.Infinite);
                    return 0;
                case "key": return Key(rest);
            }
            Console.Error.WriteLine($"swarmbuild: unknown command '{string.Join(" ", args)}'. Run 'swarmbuild help'.");
            return 1;
        }

        static void Expect(List<string> reply)
        {
            if (reply.FirstOrDefault() != "OK") throw new InvalidOperationException(string.Join(" ", reply));
        }

        static int Option(List<string> args, string name, int fallback)
        {
            int i = args.IndexOf(name);
            return i >= 0 && i + 1 < args.Count && int.TryParse(args[i + 1], out var v) ? v : fallback;
        }

        static int Agent(List<string> args)
        {
            int port = Option(args, "--port", Sb.AgentPort), slots = Option(args, "--slots", 0);
            if (args.Contains("--service"))
            {
                ServiceBase.Run(new AgentService(port, slots));
                return 0;
            }
            Sb.LogToConsole = true;
            var server = new AgentServer(Sb.LoadKey(), port, slots);
            server.Start();
            Console.WriteLine("Helper running; Ctrl+C to stop.");
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        static int Key(List<string> args)
        {
            if (args.Contains("--generate"))
            {
                var path = args.Contains("--user") ? Sb.UserKeyPath : Sb.MachineKeyPath;
                if (File.Exists(path)) { Console.WriteLine("A farm key already exists: " + path); return 0; }
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, Sb.NewKey());
                Console.WriteLine("New farm key written to " + path);
                return 0;
            }
            Console.WriteLine(File.ReadAllText(Sb.KeyPath).Trim());
            return 0;
        }

        static Dictionary<string, (int done, int failed)> Counters()
        {
            var counters = new Dictionary<string, (int, int)>();
            foreach (var f in Coordinator.Command("STATUS").Select(l => l.Split('\t')))
            {
                if (f[0] == "agent" && f.Length >= 9) counters[f[3]] = (int.Parse(f[7]), int.Parse(f[8]));
                if (f[0] == "local" && f.Length >= 5) counters["local"] = (int.Parse(f[3]), int.Parse(f[4]));
            }
            return counters;
        }

        static int Status()
        {
            foreach (var f in Coordinator.Command("STATUS").Select(l => l.Split('\t')))
            {
                if (f[0] == "agent")
                    Console.WriteLine($"{f[1],-28} {f[2],-8} {f[3],-16} cores {f[4],-3} slots {f[5],-3} running {f[6],-3} done {f[7],-5} failed {f[8],-4} {f[9]} {f[10]}");
                else if (f[0] == "local")
                    Console.WriteLine($"{"local",-28} {"",-8} {Environment.MachineName,-16} slots {f[1]}, running {f[2]}, done {f[3]}, failed {f[4]}, queued {f[5]}");
                else if (f[0] == "keyerror") Console.WriteLine("warning: " + f[1]);
            }
            return 0;
        }

        static int Build(List<string> args)
        {
            var msbuild = VisualStudio.FindMsBuild() ?? throw new InvalidOperationException("MSBuild not found (install Visual Studio or the Build Tools).");
            var before = Counters();
            // The stand-in is named cl.exe so MSBuild's file tracker writes the CL.*.tlog files incremental builds read.
            var all = new List<string>(args) { "/p:CLToolPath=" + Path.Combine(Sb.InstallDir, "msbuild") };
            if (!args.Any(a => a.StartsWith("/m", StringComparison.OrdinalIgnoreCase) || a.StartsWith("-m", StringComparison.OrdinalIgnoreCase))) all.Add("/m");
            var start = DateTime.Now;
            int code = Proc.RunInherited(msbuild, all);
            var after = Counters();
            var parts = after.Select(kv =>
            {
                before.TryGetValue(kv.Key, out var b);
                return (name: kv.Key, done: kv.Value.done - b.done, failed: kv.Value.failed - b.failed);
            }).Where(p => p.done + p.failed > 0).ToList();
            Console.WriteLine($"Swarmbuild: {parts.Sum(p => p.done + p.failed)} compile(s) in {(DateTime.Now - start).TotalSeconds:0.0}s - " +
                (parts.Count == 0 ? "nothing compiled" : string.Join(", ", parts.Select(p => $"{p.name} {p.done}" + (p.failed > 0 ? $" ({p.failed} failed)" : "")))));
            return code;
        }
    }
}
