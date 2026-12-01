using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace BlendScene.Editor
{
    /// <summary>Finds the Blender executable: user preference, project setting, env var, standard install paths.</summary>
    public static class BlenderLocator
    {
        public const string PrefKey = "BlendSceneImporter.BlenderPath";

        public static string UserPath
        {
            get => EditorPrefs.GetString(PrefKey, "");
            set => EditorPrefs.SetString(PrefKey, value ?? "");
        }

        static string s_Cached;
        static string s_CachedFrom;

        public static string Find(out string source)
        {
            foreach (var (path, src) in Candidates())
            {
                if (string.IsNullOrEmpty(path)) continue;
                string p = path.Trim().Trim('"');
                if (Application.platform == RuntimePlatform.OSXEditor && p.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                    p = Path.Combine(p, "Contents/MacOS/Blender");
                if (File.Exists(p))
                {
                    source = src;
                    return Path.GetFullPath(p);
                }
            }
            source = null;
            return null;
        }

        static IEnumerable<(string, string)> Candidates()
        {
            yield return (UserPath, "Preferences");
            var proj = BlendSceneProjectSettings.instance.blenderPath;
            if (!string.IsNullOrEmpty(proj))
            {
                string full = Path.IsPathRooted(proj) ? proj : Path.GetFullPath(Path.Combine(Application.dataPath, "..", proj));
                yield return (full, "Project Settings");
            }
            yield return (Environment.GetEnvironmentVariable("BLENDER_PATH"), "BLENDER_PATH");
            yield return (Environment.GetEnvironmentVariable("BLENDER_EXE"), "BLENDER_EXE");
            foreach (var p in AutoDetect()) yield return (p, "auto-detected");
        }

        /// <summary>Standard install locations, newest version first.</summary>
        public static List<string> AutoDetect()
        {
            var found = new List<string>();
            try
            {
                switch (Application.platform)
                {
                    case RuntimePlatform.WindowsEditor:
                        foreach (var root in new[]
                                 {
                                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
                                 })
                        {
                            if (string.IsNullOrEmpty(root)) continue;
                            var bf = Path.Combine(root, "Blender Foundation");
                            if (Directory.Exists(bf))
                                found.AddRange(Directory.GetDirectories(bf).Select(d => Path.Combine(d, "blender.exe")).Where(File.Exists));
                        }
                        var steam = @"C:\Program Files (x86)\Steam\steamapps\common\Blender\blender.exe";
                        if (File.Exists(steam)) found.Add(steam);
                        break;
                    case RuntimePlatform.OSXEditor:
                        foreach (var dir in new[] { "/Applications", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), "Applications") })
                        {
                            if (!Directory.Exists(dir)) continue;
                            foreach (var app in Directory.GetDirectories(dir, "Blender*.app"))
                            {
                                var exe = Path.Combine(app, "Contents/MacOS/Blender");
                                if (File.Exists(exe)) found.Add(exe);
                            }
                        }
                        break;
                    default:
                        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':'))
                        {
                            var exe = Path.Combine(dir, "blender");
                            if (File.Exists(exe)) found.Add(exe);
                        }
                        foreach (var exe in new[] { "/snap/bin/blender", "/usr/bin/blender", "/opt/blender/blender" })
                            if (File.Exists(exe)) found.Add(exe);
                        break;
                }
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogWarning("[Blend Scene Importer] Blender auto-detect failed: " + e.Message);
            }
            return found.Distinct().OrderByDescending(VersionFromPath).ToList();
        }

        static Version VersionFromPath(string p)
        {
            var m = Regex.Match(p, @"(\d+)\.(\d+)");
            return m.Success ? new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : new Version(0, 0);
        }

        /// <summary>Runs "blender --version" (cached per path).</summary>
        public static string GetVersion(string exe)
        {
            if (exe == s_CachedFrom) return s_Cached;
            try
            {
                var psi = new ProcessStartInfo(exe, "--version")
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                };
                using (var p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(20000);
                    var line = o.Split('\n').FirstOrDefault(l => l.StartsWith("Blender")) ?? o.Trim();
                    s_Cached = line.Trim();
                    s_CachedFrom = exe;
                    return s_Cached;
                }
            }
            catch (Exception e)
            {
                return "error: " + e.Message;
            }
        }
    }
}
