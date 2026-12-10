using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Swarmbuild
{
    /// <summary>The compiler files a helper needs to run cl.exe without Visual Studio (FASTBuild ships the same set).</summary>
    sealed class Toolchain
    {
        static readonly string[] Patterns =
        {
            "cl.exe", "cl.exe.config", "c1.dll", "c1xx.dll", "c2.dll", "atlprov.dll", "msobj140.dll", "mspdb140.dll",
            "mspdbcore.dll", "mspft140.dll", "msvcp140*.dll", "vcruntime140*.dll", "tbbmalloc.dll", @"1033\clui.dll", @"1033\mspft140ui.dll",
        };

        readonly string dir;
        readonly List<string> files = new List<string>();
        byte[] packed;

        public string ClExe { get; }
        public string Id { get; }

        public Toolchain(string clExe)
        {
            ClExe = Path.GetFullPath(clExe);
            dir = Path.GetDirectoryName(ClExe);
            foreach (var pattern in Patterns)
            {
                var sub = Path.GetDirectoryName(pattern);
                var folder = Path.Combine(dir, sub);
                if (!Directory.Exists(folder)) continue;
                foreach (var f in Directory.GetFiles(folder, Path.GetFileName(pattern)).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    files.Add(Path.Combine(sub, Path.GetFileName(f)));
            }
            // Identity from names, sizes and dates: hashing 40 MB on every compile would cost more than the compile.
            var sb = new StringBuilder();
            foreach (var rel in files)
            {
                var info = new FileInfo(Path.Combine(dir, rel));
                sb.Append(rel.ToLowerInvariant()).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
            }
            using (var sha = SHA256.Create())
                Id = string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())).Take(16).Select(b => b.ToString("x2")));
        }

        public byte[] Pack()
        {
            lock (files)
            {
                return packed ?? (packed = Wire.Deflate(Wire.Build(w =>
                {
                    w.Write(files.Count);
                    foreach (var rel in files) { w.Write(rel); Wire.WriteBytes(w, File.ReadAllBytes(Path.Combine(dir, rel))); }
                })));
            }
        }
    }

    /// <summary>One cl.exe command line split into what the farm needs.</summary>
    sealed class ClCommand
    {
        public sealed class Source { public string Path; public bool IsC; }

        public readonly List<Source> Sources = new List<Source>();
        public readonly List<string> PreprocessArgs = new List<string>();  // everything that shapes preprocessing
        public readonly List<string> RemoteArgs = new List<string>();      // what compiling the preprocessed file still needs
        public bool CompileOnly, ShowIncludes, WantsPdb;
        public string ObjOut;      // /Fo value: file, folder (trailing slash) or null
        public string PdbOut;      // /Fd value when /Zi or /ZI asked for a compiler PDB
        public string Unsupported; // reason to hand the whole command to the real cl.exe

        // Options whose value may be the next argument ("/D NAME", "/I dir").
        static readonly string[] SeparateValue = { "D", "U", "I", "FI", "FU", "AI", "external:I", "external:env" };
        // Include and force-include paths do not exist on a helper and mean nothing after preprocessing.
        static readonly string[] PreprocessOnly = { "I", "FI", "FU", "AI", "external:I", "external:env:" };
        // Outputs or modes a helper cannot produce: run those locally, untouched.
        static readonly string[] LocalOnly =
        {
            "Yc", "Yu", "Fa", "FA", "Fr", "FR", "doc", "analyze", "sourceDependencies", "scanDependencies", "interface",
            "internalPartition", "ifcOutput", "exportHeader", "headerUnit", "translateInclude", "reference", "link", "ZW", "clr",
        };
        static readonly string[] SourceExtensions = { ".c", ".cc", ".cpp", ".cxx", ".c++" };

        public static ClCommand Parse(IList<string> args)
        {
            var cmd = new ClCommand();
            bool forceC = false, forceCpp = false;
            for (int i = 0; i < args.Count; i++)
            {
                var a = args[i];
                if (a.Length > 1 && (a[0] == '/' || a[0] == '-'))
                {
                    var o = a.Substring(1);
                    if (o == "c") { cmd.CompileOnly = true; continue; }
                    if (o == "TC") { forceC = true; continue; }
                    if (o == "TP") { forceCpp = true; continue; }
                    if (o.StartsWith("Tc") || o.StartsWith("Tp"))
                    {
                        var file = o.Length > 2 ? o.Substring(2) : (i + 1 < args.Count ? args[++i] : "");
                        cmd.Sources.Add(new Source { Path = file, IsC = o[1] == 'c' });
                        continue;
                    }
                    if (o.StartsWith("Fo")) { cmd.ObjOut = o.Substring(2).TrimStart(':'); continue; }
                    if (o.StartsWith("Fd")) { cmd.PdbOut = o.Substring(2).TrimStart(':'); continue; }
                    if (o.StartsWith("MP") || o.StartsWith("Fi") || o.StartsWith("Fp") || o == "FS") continue;
                    if (o == "Zi" || o == "ZI" || o == "Z7") { cmd.RemoteArgs.Add("/Z7"); cmd.WantsPdb |= o != "Z7"; continue; } // debug info in the .obj: no shared PDB
                    if (o == "showIncludes") { cmd.ShowIncludes = true; continue; }
                    if (o == "P" || o == "E" || o == "EP" || o == "Zs" || LocalOnly.Any(p => o.StartsWith(p)))
                    {
                        cmd.Unsupported = a;
                        continue;
                    }
                    var values = new List<string> { a };
                    if (SeparateValue.Contains(o) && i + 1 < args.Count) values.Add(args[++i]);
                    if (!PreprocessOnly.Any(p => o.StartsWith(p))) { cmd.PreprocessArgs.AddRange(values); cmd.RemoteArgs.AddRange(values); continue; }
                    // Absolute include paths give absolute #line directives: diagnostics then name the real files wherever the .i compiles.
                    var name = PreprocessOnly.First(p => o.StartsWith(p));
                    if (values.Count == 2) values[1] = Absolute(values[1], name);
                    else if (o.Length > name.Length) values[0] = a.Substring(0, name.Length + 1) + Absolute(o.Substring(name.Length), name);
                    cmd.PreprocessArgs.AddRange(values);
                    continue;
                }
                var ext = Path.GetExtension(a).ToLowerInvariant();
                if (SourceExtensions.Contains(ext)) cmd.Sources.Add(new Source { Path = a, IsC = ext == ".c" });
                else cmd.Unsupported = a; // objects, libraries...: only a link would use them
            }
            foreach (var s in cmd.Sources)
            {
                if (forceC) s.IsC = true;
                if (forceCpp) s.IsC = false;
            }
            if (cmd.ObjOut != null && cmd.Sources.Count > 1 && !IsFolder(cmd.ObjOut)) cmd.Unsupported = "/Fo file with several sources";
            return cmd;
        }

        static string Absolute(string path, string option)
        {
            if (option == "external:env:" || option == "FU" || path.Length == 0) return path;
            try { return Path.GetFullPath(path); } catch (ArgumentException) { return path; } catch (NotSupportedException) { return path; }
        }

        static bool IsFolder(string path) => path.EndsWith("\\") || path.EndsWith("/") || Directory.Exists(path);

        public string ObjFor(Source s)
        {
            var name = Path.GetFileNameWithoutExtension(s.Path) + ".obj";
            if (string.IsNullOrEmpty(ObjOut)) return name;
            return IsFolder(ObjOut) ? Path.Combine(ObjOut, name) : ObjOut;
        }
    }

    /// <summary>Lease on a compile slot from the local coordinator; released when disposed or when the connection drops.</summary>
    sealed class Lease : IDisposable
    {
        TcpClientHolder conn;
        public string Endpoint;  // null = compile locally
        public string Agent = "local";
        bool reported;

        sealed class TcpClientHolder
        {
            public System.Net.Sockets.TcpClient Client;
            public StreamReader Reader;
            public StreamWriter Writer;
        }

        public static Lease Acquire(string file)
        {
            var lease = new Lease();
            try
            {
                var client = Coordinator.ConnectLocal(autoStart: true);
                if (client == null) return lease;
                var s = client.GetStream();
                var h = new TcpClientHolder
                {
                    Client = client,
                    Reader = new StreamReader(s, new UTF8Encoding(false)),
                    Writer = new StreamWriter(s, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" },
                };
                lease.conn = h;
                h.Writer.WriteLine("ACQUIRE " + Path.GetFileName(file));
                var reply = (h.Reader.ReadLine() ?? "").Split(' ');
                if (reply[0] == "REMOTE" && reply.Length >= 3) { lease.Endpoint = reply[1]; lease.Agent = reply[2]; }
            }
            catch (IOException) { lease.Endpoint = null; }
            catch (System.Net.Sockets.SocketException) { lease.Endpoint = null; }
            return lease;
        }

        public void Report(string status)
        {
            if (reported || conn == null) return;
            reported = true;
            try { conn.Writer.WriteLine("DONE " + status); conn.Reader.ReadLine(); }
            catch (IOException) { }
        }

        public void Dispose()
        {
            if (conn == null) return;
            Report("lost");
            conn.Client.Dispose();
            conn = null;
        }
    }

    static class Wrapper
    {
        static readonly object outputLock = new object();

        /// <summary>Expands @response files the way cl.exe does (UTF-16 or UTF-8 with BOM, else ANSI).</summary>
        public static List<string> ExpandResponseFiles(IEnumerable<string> args, int depth = 0)
        {
            var list = new List<string>();
            foreach (var a in args)
            {
                if (a.StartsWith("@") && depth < 4)
                {
                    var bytes = File.ReadAllBytes(a.Substring(1));
                    string text;
                    if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
                    else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
                    else text = Encoding.Default.GetString(bytes);
                    list.AddRange(ExpandResponseFiles(Proc.Split(text.Replace('\r', ' ').Replace('\n', ' ')), depth + 1));
                }
                else list.Add(a);
            }
            return list;
        }

        static void Emit(byte[] bytes)
        {
            if (bytes.Length == 0) return;
            lock (outputLock)
            {
                var stdout = Console.OpenStandardOutput();
                stdout.Write(bytes, 0, bytes.Length);
                stdout.Flush();
            }
        }

        static void Emit(string text) => Emit(Encoding.Default.GetBytes(text));

        /// <summary>cl.exe-compatible entry: every source of the command is preprocessed here and compiled on the farm.</summary>
        public static int Run(string realCl, IList<string> rawArgs)
        {
            if (realCl == null || !File.Exists(realCl))
            {
                Console.Error.WriteLine("swarmbuild: cannot find the real cl.exe (put it on PATH, or pass its path first).");
                return 2;
            }
            ClCommand cmd;
            try { cmd = ClCommand.Parse(ExpandResponseFiles(rawArgs)); }
            catch (IOException e) { Console.Error.WriteLine("swarmbuild: " + e.Message); return 2; }
            if (!cmd.CompileOnly || cmd.Sources.Count == 0 || cmd.Unsupported != null || Environment.GetEnvironmentVariable("SWARMBUILD_DISABLE") == "1")
                return Proc.RunInherited(realCl, rawArgs);

            var toolchain = new Toolchain(realCl);
            byte[] key = null;
            try { key = Sb.LoadKey(); } catch (InvalidOperationException e) { Emit("swarmbuild: " + e.Message + " Compiling locally.\r\n"); }

            var temp = Path.Combine(Path.GetTempPath(), "swarmbuild");
            Directory.CreateDirectory(temp);
            EnsureCompilerPdb(cmd, toolchain, temp);
            int failures = 0;
            var preprocessGate = new SemaphoreSlim(Environment.ProcessorCount);
            var queue = new Queue<ClCommand.Source>(cmd.Sources);
            var workers = Enumerable.Range(0, Math.Min(cmd.Sources.Count, 64)).Select(_ => new Thread(() =>
            {
                while (true)
                {
                    ClCommand.Source src;
                    lock (queue) { if (queue.Count == 0) return; src = queue.Dequeue(); }
                    try { if (!CompileOne(cmd, src, toolchain, key, temp, preprocessGate)) Interlocked.Increment(ref failures); }
                    catch (Exception e)
                    {
                        Emit($"{src.Path}: error SWB0001: swarmbuild: {e.Message}\r\n");
                        Interlocked.Increment(ref failures);
                    }
                }
            })).ToList();
            workers.ForEach(t => t.Start());
            workers.ForEach(t => t.Join());
            return failures == 0 ? 0 : 2;
        }

        /// <summary>
        /// Objects carry their debug info (/Z7), so no compiler PDB gets written; but MSBuild recompiles everything when the
        /// /Fd file is missing. Create a real (empty) one: plain builds into the same folder can still use it.
        /// </summary>
        static void EnsureCompilerPdb(ClCommand cmd, Toolchain toolchain, string temp)
        {
            if (!cmd.WantsPdb || string.IsNullOrEmpty(cmd.PdbOut) || cmd.PdbOut.EndsWith("\\") || cmd.PdbOut.EndsWith("/") || File.Exists(cmd.PdbOut)) return;
            var dir = Path.Combine(temp, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var empty = Path.Combine(dir, "empty.cpp");
                File.WriteAllText(empty, "");
                Proc.RunCaptured(toolchain.ClExe, new List<string> { "/nologo", "/c", "/Zi", "/FS", "/Fd" + Path.GetFullPath(cmd.PdbOut), "/Fo" + Path.Combine(dir, "empty.obj"), empty }, dir, dir);
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        }

        static bool CompileOne(ClCommand cmd, ClCommand.Source src, Toolchain toolchain, byte[] key, string temp, SemaphoreSlim preprocessGate)
        {
            var obj = cmd.ObjFor(src);
            var ii = Path.Combine(temp, Guid.NewGuid().ToString("N") + ".i");
            byte[] preprocessed;
            preprocessGate.Wait();
            try
            {
                var args = new List<string>(cmd.PreprocessArgs) { "/nologo", "/P", "/Fi" + ii };
                if (cmd.ShowIncludes) args.Add("/showIncludes");
                // Absolute: the main file's #line must name it from anywhere (note: __FILE__ becomes absolute too, as under MSBuild).
                args.Add((src.IsC ? "/Tc" : "/Tp") + Path.GetFullPath(src.Path));
                var pp = Proc.RunCaptured(toolchain.ClExe, args, Environment.CurrentDirectory, temp);
                if (pp.ExitCode != 0)
                {
                    Emit(pp.Output);
                    return false;
                }
                preprocessed = File.ReadAllBytes(ii);
                // cl prints the file name, /showIncludes notes and preprocessor warnings now; Ninja reads the notes for dependencies.
                Emit(pp.Output);
            }
            finally
            {
                preprocessGate.Release();
                try { File.Delete(ii); } catch (IOException) { }
            }

            UnitResult result = null;
            using (var lease = key == null ? new Lease() : Lease.Acquire(src.Path))
            {
                if (lease.Endpoint != null)
                {
                    try
                    {
                        result = AgentClient.Compile(lease.Endpoint, key, toolchain, cmd.RemoteArgs, Path.GetFileName(src.Path), src.IsC, preprocessed);
                        result.Where = lease.Agent;
                    }
                    catch (Exception e) when (!(e is OutOfMemoryException))
                    {
                        lease.Report("neterr");
                        Sb.Log($"{lease.Agent} failed on {src.Path}, compiling locally: {e.Message}");
                    }
                }
                if (result == null)
                    result = Unit.Compile(toolchain.ClExe, cmd.RemoteArgs, Path.GetFileName(src.Path), src.IsC, preprocessed, temp);
                var text = Encoding.Default.GetString(result.Output);
                lease.Report(result.ExitCode != 0 ? "fail" : text.Contains(": warning ") ? "warn" : "ok");
            }
            if (result.Obj != null)
            {
                var objDir = Path.GetDirectoryName(Path.GetFullPath(obj));
                Directory.CreateDirectory(objDir);
                File.WriteAllBytes(obj, result.Obj);
            }
            Emit(result.Output);
            return result.ExitCode == 0;
        }
    }
}
