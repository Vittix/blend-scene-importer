using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace BlendScene.Editor
{
    /// <summary>Runs Blender headless with the exporter script.</summary>
    public static class BlenderRunner
    {
        public sealed class Result
        {
            public bool ok;
            public string error;
            public string log;
            public double seconds;
        }

        public static string ExporterScriptPath() => ScriptPath("blendscene_export.py");

        public static string ScriptPath(string scriptName)
        {
            var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(BlenderRunner).Assembly);
            if (info != null)
            {
                var p = Path.Combine(info.resolvedPath, "BlenderScripts~", scriptName);
                if (File.Exists(p)) return p;
            }
            // Package copied into Assets/: walk up from this script.
            foreach (var guid in AssetDatabase.FindAssets("BlenderRunner t:MonoScript"))
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(AssetDatabase.GUIDToAssetPath(guid)));
                for (int i = 0; i < 4 && dir != null; i++, dir = Path.GetDirectoryName(dir))
                {
                    var p = Path.Combine(dir, "BlenderScripts~", scriptName);
                    if (File.Exists(p)) return p;
                }
            }
            return null;
        }

        static string Quote(string a)
        {
            if (string.IsNullOrEmpty(a)) return "\"\"";
            if (a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return a;
            // Windows CommandLineToArgv rules (also fine for mono/.NET on macOS/Linux)
            var sb = new StringBuilder("\"");
            int bs = 0;
            foreach (char c in a)
            {
                if (c == '\\') { bs++; continue; }
                if (c == '"') { sb.Append('\\', bs * 2 + 1).Append('"'); bs = 0; continue; }
                sb.Append('\\', bs).Append(c);
                bs = 0;
            }
            sb.Append('\\', bs * 2).Append('"');
            return sb.ToString();
        }

        /// <summary>Runs a package script in an empty headless Blender: blender -b --python script -- args.</summary>
        public static Result RunScript(string blenderExe, string scriptName, System.Collections.Generic.IEnumerable<string> scriptArgs,
            string workDir, int timeoutSeconds)
        {
            var res = new Result();
            var script = ScriptPath(scriptName);
            if (script == null) { res.error = scriptName + " not found (package incomplete?)."; return res; }
            var args = "-b --factory-startup -noaudio -Y --python-exit-code 3 --python " + Quote(script) + " -- " +
                       string.Join(" ", scriptArgs.Select(Quote));
            var log = new StringBuilder();
            var sw = Stopwatch.StartNew();
            try
            {
                var psi = new ProcessStartInfo(blenderExe, args)
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                    WorkingDirectory = workDir, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                };
                using (var p = new Process { StartInfo = psi })
                {
                    p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
                    p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(Math.Max(10, timeoutSeconds) * 1000))
                    {
                        try { p.Kill(); } catch { /* gone */ }
                        res.error = $"Blender did not finish within {timeoutSeconds}s.";
                    }
                    else
                    {
                        p.WaitForExit();
                        if (p.ExitCode != 0) res.error = $"Blender exited with code {p.ExitCode}.";
                    }
                }
            }
            catch (Exception e) { res.error = "Could not start Blender: " + e.Message; }
            res.seconds = sw.Elapsed.TotalSeconds;
            lock (log) res.log = log.ToString();
            try { File.WriteAllText(Path.Combine(workDir, "blender.log"), res.log); } catch { /* ignore */ }
            var status = Path.Combine(workDir, "status.json");
            if (File.Exists(status))
            {
                var st = J.Obj(Json.Parse(File.ReadAllText(status)));
                if (!J.B(st, "ok")) res.error = "Blender failed: " + J.Str(st, "error") + "\n" + J.Str(st, "traceback");
            }
            else if (res.error == null) res.error = "Blender did not run the script (no status file).";
            res.ok = res.error == null;
            if (!res.ok)
                res.error += "\n--- Blender output (last lines) ---\n" + string.Join("\n", res.log.Split('\n').Reverse().Take(40).Reverse());
            return res;
        }

        public static Result Export(string blenderExe, string blendFile, string outDir, string optionsJson, string overridesJson,
            bool allowScripts, int timeoutSeconds)
        {
            var res = new Result();
            var script = ExporterScriptPath();
            if (script == null)
            {
                res.error = "Exporter script blendscene_export.py not found (package incomplete?).";
                return res;
            }
            Directory.CreateDirectory(outDir);
            var optPath = Path.Combine(outDir, "options.json");
            var ovPath = Path.Combine(outDir, "overrides.json");
            File.WriteAllText(optPath, optionsJson, new UTF8Encoding(false));
            File.WriteAllText(ovPath, overridesJson, new UTF8Encoding(false));

            var args = string.Join(" ", new[]
            {
                "-b", "--factory-startup", "-noaudio", allowScripts ? "-y" : "-Y",
                Quote(blendFile),
                "--python-exit-code", "3",
                "--python", Quote(script),
                "--", "--out", Quote(outDir), "--options", Quote(optPath), "--overrides", Quote(ovPath),
            });

            var log = new StringBuilder();
            var sw = Stopwatch.StartNew();
            try
            {
                var psi = new ProcessStartInfo(blenderExe, args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(blendFile) ?? outDir,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                using (var p = new Process { StartInfo = psi })
                {
                    p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
                    p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(Math.Max(10, timeoutSeconds) * 1000))
                    {
                        try { p.Kill(); } catch { /* already gone */ }
                        res.error = $"Blender did not finish within {timeoutSeconds}s (Project Settings > Blend Scene Importer > Timeout).";
                    }
                    else
                    {
                        p.WaitForExit(); // flush async output
                        if (p.ExitCode != 0) res.error = $"Blender exited with code {p.ExitCode}.";
                    }
                }
            }
            catch (Exception e)
            {
                res.error = "Could not start Blender: " + e.Message;
            }
            res.seconds = sw.Elapsed.TotalSeconds;
            lock (log) res.log = log.ToString();
            try { File.WriteAllText(Path.Combine(outDir, "blender.log"), res.log); } catch { /* ignore */ }

            var status = Path.Combine(outDir, "status.json");
            if (File.Exists(status))
            {
                var st = J.Obj(Json.Parse(File.ReadAllText(status)));
                if (!J.B(st, "ok")) res.error = "Blender export failed: " + J.Str(st, "error") + "\n" + J.Str(st, "traceback");
            }
            else if (res.error == null)
            {
                res.error = "Blender did not run the exporter (no status file). Is this a valid .blend for this Blender version?";
            }
            if (res.error == null && !File.Exists(Path.Combine(outDir, "manifest.json")))
                res.error = "Exporter produced no manifest.";
            res.ok = res.error == null;
            if (!res.ok)
            {
                var tail = string.Join("\n", res.log.Split('\n').Reverse().Take(40).Reverse());
                res.error += "\n--- Blender output (last lines) ---\n" + tail;
            }
            return res;
        }
    }
}
