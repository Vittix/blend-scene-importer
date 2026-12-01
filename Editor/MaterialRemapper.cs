using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace BlendScene.Editor
{
    /// <summary>
    /// Finds project materials with the same name as the Blender materials and stores them as importer remaps
    /// (externalObjects in the .blend.meta, so they are version controlled like ModelImporter remaps).
    /// </summary>
    public static class MaterialRemapper
    {
        public class Result
        {
            public readonly List<(string blender, Material material)> matched = new List<(string, Material)>();
            public readonly List<string> missing = new List<string>();
            public readonly List<string> ambiguous = new List<string>();
            public int byGuid;

            public string Summary(int maxLines = 25)
            {
                var sb = new StringBuilder();
                sb.AppendLine($"Remapped: {matched.Count} ({byGuid} by original asset, {matched.Count - byGuid} by name)   Not found: {missing.Count}");
                if (ambiguous.Count > 0)
                {
                    sb.AppendLine().AppendLine("Several materials with the same name, the closest to the search folder was used:");
                    foreach (var a in ambiguous.Take(maxLines)) sb.AppendLine("  " + a);
                }
                if (missing.Count > 0)
                {
                    sb.AppendLine().AppendLine("Not found (the generated material is kept):");
                    foreach (var m in missing.Take(maxLines)) sb.AppendLine("  " + m);
                    if (missing.Count > maxLines) sb.AppendLine($"  … {missing.Count - maxLines} more");
                }
                return sb.ToString();
            }
        }

        static readonly Regex BlenderSuffix = new Regex(@"\.\d{3,}$");
        static readonly Regex InstanceSuffix = new Regex(@"\s*\(Instance\)$");

        /// <summary>Name variants tried in order: exact, without Blender ".001" suffix, without " (Instance)".</summary>
        public static IEnumerable<string> Candidates(string blenderName)
        {
            yield return blenderName;
            var a = BlenderSuffix.Replace(blenderName, "");
            if (a != blenderName) yield return a;
            var b = InstanceSuffix.Replace(a, "");
            if (b != a) yield return b;
        }

        /// <param name="folder">Project folder ("Assets/..."), searched recursively. Empty = whole project (Assets and Packages).</param>
        /// <param name="overwrite">Replace remaps that are already set.</param>
        /// <param name="assetGuids">Optional, parallel to blenderNames: GUID of the source .mat written by the Unity → Blender export. Tried first.</param>
        public static Result SearchAndRemap(BlendSceneImporter imp, IList<string> blenderNames, IList<string> assetGuids, string folder, bool overwrite)
        {
            var res = new Result();
            folder = (folder ?? "").Trim().TrimEnd('/');
            string[] roots = string.IsNullOrEmpty(folder) ? null : new[] { folder };
            var guids = roots == null ? AssetDatabase.FindAssets("t:Material") : AssetDatabase.FindAssets("t:Material", roots);

            // name (case-insensitive) -> asset paths
            var byName = new Dictionary<string, List<string>>(System.StringComparer.OrdinalIgnoreCase);
            foreach (var g in guids)
            {
                var path = AssetDatabase.GUIDToAssetPath(g);
                if (!path.EndsWith(".mat", System.StringComparison.OrdinalIgnoreCase)) continue; // skip sub-assets of models/.blend
                var n = System.IO.Path.GetFileNameWithoutExtension(path);
                if (!byName.TryGetValue(n, out var list)) byName[n] = list = new List<string>();
                list.Add(path);
            }

            var map = imp.GetExternalObjectMap();
            var importDir = System.IO.Path.GetDirectoryName(imp.assetPath)?.Replace('\\', '/') ?? "";
            var seen = new HashSet<string>();
            for (int i = 0; i < blenderNames.Count; i++)
            {
                var name = blenderNames[i];
                if (!seen.Add(name)) continue;
                var id = new AssetImporter.SourceAssetIdentifier(typeof(Material), name);
                if (!overwrite && map.TryGetValue(id, out var existing) && existing != null)
                {
                    res.matched.Add((name, existing as Material));
                    continue;
                }
                var guid = assetGuids != null && i < assetGuids.Count ? assetGuids[i] : null;
                if (!string.IsNullOrEmpty(guid))
                {
                    var gp = AssetDatabase.GUIDToAssetPath(guid);
                    var gm = string.IsNullOrEmpty(gp) || !gp.EndsWith(".mat", System.StringComparison.OrdinalIgnoreCase) ? null : AssetDatabase.LoadAssetAtPath<Material>(gp);
                    if (gm != null)
                    {
                        imp.AddRemap(id, gm);
                        res.matched.Add((name, gm));
                        res.byGuid++;
                        continue;
                    }
                }
                List<string> paths = null;
                foreach (var c in Candidates(name))
                    if (byName.TryGetValue(c, out paths)) break;
                if (paths == null || paths.Count == 0)
                {
                    res.missing.Add(name);
                    continue;
                }
                // prefer exact-case name, then the path closest to the search folder / the .blend
                var anchor = string.IsNullOrEmpty(folder) ? importDir : folder;
                var best = paths
                    .OrderByDescending(p => System.IO.Path.GetFileNameWithoutExtension(p) == name)
                    .ThenByDescending(p => CommonPrefix(p, anchor))
                    .ThenBy(p => p.Length)
                    .First();
                if (paths.Count > 1) res.ambiguous.Add($"{name} → {best}  ({paths.Count} found)");
                var mat = AssetDatabase.LoadAssetAtPath<Material>(best);
                if (mat == null) { res.missing.Add(name); continue; }
                imp.AddRemap(id, mat);
                res.matched.Add((name, mat));
            }
            return res;
        }

        static int CommonPrefix(string a, string b)
        {
            int n = Mathf.Min(a.Length, b.Length), i = 0;
            while (i < n && char.ToLowerInvariant(a[i]) == char.ToLowerInvariant(b[i])) i++;
            return i;
        }

        /// <summary>Converts an absolute folder picked with a panel into a project path ("Assets/...", "Packages/..."); null if outside.</summary>
        public static string ToProjectPath(string absolute)
        {
            if (string.IsNullOrEmpty(absolute)) return null;
            var root = System.IO.Path.GetFullPath(".").Replace('\\', '/').TrimEnd('/') + "/";
            var f = absolute.Replace('\\', '/').TrimEnd('/');
            if (f + "/" == root) return "";
            return f.StartsWith(root, System.StringComparison.OrdinalIgnoreCase) ? f.Substring(root.Length) : null;
        }
    }
}
