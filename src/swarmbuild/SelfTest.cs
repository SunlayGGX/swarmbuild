using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Swarmbuild
{
    /// <summary>'swarmbuild selftest': parser, wire format, and a real compile through an in-process helper.</summary>
    static class SelfTest
    {
        static int failures;

        static void Check(bool ok, string what)
        {
            Console.WriteLine((ok ? "ok    " : "FAIL  ") + what);
            if (!ok) failures++;
        }

        static bool Throws(Action action)
        {
            try { action(); return false; } catch (Exception) { return true; }
        }

        public static int Run()
        {
            var c = ClCommand.Parse(new[] { "/c", "/Zi", "/nologo", "/W3", "/D", "NDEBUG", "/I", "inc dir", "/FIforce.h", @"/Fox64\Release\", @"/Fdx64\Release\vc.pdb", "/MP", "/EHsc", "a.cpp", "b.c" });
            Check(c.CompileOnly && c.Sources.Count == 2 && c.Unsupported == null, "parse: two sources, compile only");
            Check(!c.Sources[0].IsC && c.Sources[1].IsC, "parse: language from extension");
            Check(c.ObjFor(c.Sources[0]) == @"x64\Release\a.obj", "parse: /Fo folder");
            Check(c.RemoteArgs.Contains("/Z7") && !c.RemoteArgs.Any(a => a.StartsWith("/I") || a == "inc dir" || a.StartsWith("/FI") || a.StartsWith("/Fd") || a.StartsWith("/MP")),
                "parse: helper gets /Z7, no include paths, no PDB");
            Check(c.WantsPdb && c.PdbOut == @"x64\Release\vc.pdb", "parse: /Zi + /Fd asks for the compiler PDB");
            Check(c.PreprocessArgs.Contains(Path.GetFullPath("inc dir")) && c.PreprocessArgs.Contains("/FI" + Path.GetFullPath("force.h")), "parse: include paths made absolute for preprocessing");
            Check(c.PreprocessArgs.Contains("NDEBUG"), "parse: preprocessing keeps /D");
            var ninja = ClCommand.Parse(new[] { "/nologo", "/TP", "-DX=1", "/showIncludes", @"/FoCMakeFiles\x.dir\a.cpp.obj", "/FdTARGET_COMPILE_PDB", "/FS", "-c", @"src\a.c" });
            Check(ninja.ShowIncludes && !ninja.Sources[0].IsC && ninja.ObjFor(ninja.Sources[0]) == @"CMakeFiles\x.dir\a.cpp.obj", "parse: CMake/Ninja command line");
            Check(ClCommand.Parse(new[] { "/c", "/Yupch.h", "a.cpp" }).Unsupported != null, "parse: precompiled headers stay local");
            Check(!ClCommand.Parse(new[] { "a.cpp" }).CompileOnly, "parse: compile+link is not distributed");

            var tricky = new[] { "plain", "with space", "quote\"inside", @"trail\", @"trail space\", "", "a\\\\\"b" };
            Check(Proc.Split(Proc.Join(tricky)).SequenceEqual(tricky), "command line quote/split round trip");

            var key = Encoding.UTF8.GetBytes(Sb.NewKey());
            byte[] an = Wire.RandomBytes(32), cn = Wire.RandomBytes(32), payload = Encoding.UTF8.GetBytes("hello farm");
            var sealedMsg = Wire.Seal(key, an, cn, 1, payload);
            Check(Wire.Open(key, an, cn, 1, sealedMsg).SequenceEqual(payload), "HMAC: open sealed message");
            Check(Throws(() => Wire.Open(key, an, cn, 2, sealedMsg)), "HMAC: wrong direction rejected");
            Check(Throws(() => Wire.Open(Encoding.UTF8.GetBytes(Sb.NewKey()), an, cn, 1, sealedMsg)), "HMAC: wrong key rejected");
            sealedMsg[0] ^= 1;
            Check(Throws(() => Wire.Open(key, an, cn, 1, sealedMsg)), "HMAC: tampered payload rejected");
            var blob = Enumerable.Range(0, 100000).Select(i => (byte)(i % 251)).ToArray();
            Check(Wire.Inflate(Wire.Deflate(blob)).SequenceEqual(blob), "deflate round trip");
            Check(Sb.NormalizeEndpoint("host:31800") == "host" && Sb.NormalizeEndpoint("10.0.0.2:4000") == "10.0.0.2:4000" && Throws(() => Sb.NormalizeEndpoint("a b")), "endpoint parsing");
            Check(MonitorApp.IsNewer("v0.2.0", "0.1.0") && !MonitorApp.IsNewer("0.1.0", "0.1.0") && !MonitorApp.IsNewer("0.0.9", "0.1.0"), "update version compare");

            var cl = VisualStudio.FindCl() ?? Proc.FindOnPath("cl.exe", Sb.SelfDir);
            if (cl == null) Console.WriteLine("skip  end-to-end compile: no MSVC found");
            else EndToEnd(cl, key);

            Console.WriteLine(failures == 0 ? "selftest passed" : $"selftest: {failures} failure(s)");
            return failures == 0 ? 0 : 1;
        }

        static void EndToEnd(string cl, byte[] key)
        {
            var dir = Path.Combine(Path.GetTempPath(), "swarmbuild-selftest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(dir, "inc"));
            var agent = new AgentServer(key, 0, 2, Path.Combine(dir, "agent"));
            try
            {
                File.WriteAllText(Path.Combine(dir, "inc", "value.h"), "#define VALUE 42\n");
                File.WriteAllText(Path.Combine(dir, "good.cpp"), "#include \"value.h\"\nint good() { return VALUE; }\n");
                File.WriteAllText(Path.Combine(dir, "bad.cpp"), "int bad() { return missing_name; }\n");
                agent.Start();
                var endpoint = "127.0.0.1:" + agent.Port;
                Check(AgentClient.Ping(endpoint, key).Slots == 2, "helper answers ping");
                Check(Throws(() => AgentClient.Ping(endpoint, Encoding.UTF8.GetBytes(Sb.NewKey()))), "helper refuses a wrong farm key");

                byte[] Preprocess(string file)
                {
                    var ii = Path.Combine(dir, file + ".i");
                    var r = Proc.RunCaptured(cl, new List<string> { "/nologo", "/I" + Path.Combine(dir, "inc"), "/P", "/Fi" + ii, "/Tp" + Path.Combine(dir, file) }, dir, dir);
                    if (r.ExitCode != 0) throw new InvalidOperationException(Encoding.Default.GetString(r.Output));
                    return File.ReadAllBytes(ii);
                }
                var toolchain = new Toolchain(cl);
                var source = Preprocess("good.cpp");
                // Four compiles at once on an empty cache: one uploads the toolchain, the others wait for it.
                var results = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
                    AgentClient.Compile(endpoint, key, toolchain, new List<string> { "/O2", "/EHsc" }, "good.cpp", false, source)))).Result;
                Check(results.All(r => r.ExitCode == 0 && r.Obj != null && r.Obj.Length > 100), "4 parallel remote compiles with toolchain upload");
                var bad = AgentClient.Compile(endpoint, key, toolchain, new List<string> { "/EHsc" }, "bad.cpp", false, Preprocess("bad.cpp"));
                var text = Encoding.Default.GetString(bad.Output);
                Check(bad.ExitCode != 0 && bad.Obj == null && text.Contains("error C2065") && text.Contains(Path.Combine(dir, "bad.cpp") + "(1)"), "compile error names the original file and line");
            }
            catch (Exception e)
            {
                Check(false, "end-to-end: " + e.Message);
            }
            finally
            {
                agent.Stop();
                try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
