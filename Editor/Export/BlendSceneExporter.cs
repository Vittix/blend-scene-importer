using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace BlendScene.Editor
{
    public enum ExportFormat { Blend, Fbx, BlendAndFbx }
    public enum FbxPreset { Unity, DCC }
    public enum ExportScope { Selection, ActiveScene, AllOpenScenes }
    public enum LodExport { LOD0Only, AllLODs }
    public enum SkinnedExport { Skip, BindPose, CurrentPose }

    [Serializable]
    public sealed class BlendSceneExportSettings
    {
        public ExportScope scope = ExportScope.Selection;
        public ExportFormat format = ExportFormat.Blend;
        [Tooltip("Unity: axes and scale baked into the geometry so the FBX re-imports in Unity without -90° rotations. DCC: standard Blender FBX for Maya/Max/Blender.")]
        public FbxPreset fbxPreset = FbxPreset.Unity;
        public string outputPath = "";
        public bool includeInactive = false;
        [Tooltip("Leave out GameObjects with nothing to export below them (UI, managers, triggers, empty groups). Objects carrying Blender custom properties (BlendObjectInfo) are kept.")]
        public bool skipEmptyObjects = true;
        public bool includeLights = true;
        public bool includeCameras = true;
        public bool includeMaterials = true;
        [Tooltip("Prefab and model instances without overrides become Blender Collection Instances (one collection per prefab).")]
        public bool prefabsAsCollections = true;
        public LodExport lods = LodExport.LOD0Only;
        [Tooltip("Skip: skinned meshes are left out, together with their bones and any hierarchy that only holds them (objects attached to bones, e.g. weapons, are kept). Bind Pose / Current Pose: exported as static meshes.")]
        public SkinnedExport skinnedMeshes = SkinnedExport.Skip;
        [Tooltip("Instance groups (BlendInstancedRenderer) with at least this many copies become Geometry Nodes instances in Blender; smaller ones become linked duplicates.")]
        public int gnInstanceThreshold = 500;
        [Tooltip("Rebuild quads from triangle pairs (nicer for editing in Blender).")]
        public bool joinTrianglesToQuads = true;
        public bool packTextures = true;
        [Tooltip("Roots keep their world position (off = each exported root at the origin).")]
        public bool keepWorldPosition = true;
        public bool openInBlender = false;

        const string PrefKey = "BlendSceneExporter.Settings";
        public static BlendSceneExportSettings Load()
        {
            var s = new BlendSceneExportSettings();
            var json = EditorPrefs.GetString(PrefKey, "");
            if (!string.IsNullOrEmpty(json)) EditorJsonUtility.FromJsonOverwrite(json, s);
            return s;
        }

        public void Save() => EditorPrefs.SetString(PrefKey, EditorJsonUtility.ToJson(this));
    }

    /// <summary>
    /// Unity -> Blender / FBX exporter. Writes the exchange folder (manifest.json, data.bin, textures/) in
    /// Unity space and runs Blender (blendscene_unity_to_blend.py), which applies the inverse of the import
    /// axis conversion and preserves instancing (shared meshes, prefabs, GPU instances).
    /// </summary>
    public static class BlendSceneExporter
    {
        public sealed class Result
        {
            public bool ok;
            public string error;
            public string blendPath;
            public string fbxPath;
            public List<string> warnings = new List<string>();
            public string stats;
        }

        public static Result Export(BlendSceneExportSettings s, IList<GameObject> roots, string sceneName)
        {
            var res = new Result();
            if (EditorApplication.isPlaying)
            {
                res.error = "Export works in Edit mode only (meshes without Read/Write are readable only there).";
                return res;
            }
            var exe = BlenderLocator.Find(out _);
            if (exe == null) { res.error = "Blender executable not found (Preferences > Blend Scene Importer)."; return res; }
            if (roots == null || roots.Count == 0) { res.error = "Nothing to export."; return res; }
            if (string.IsNullOrEmpty(s.outputPath)) { res.error = "Choose an output file."; return res; }

            string basePath = Path.ChangeExtension(Path.GetFullPath(s.outputPath), null);
            res.blendPath = s.format != ExportFormat.Fbx ? basePath + ".blend" : "";
            res.fbxPath = s.format != ExportFormat.Blend ? basePath + ".fbx" : "";
            string work = Path.Combine(Path.GetFullPath("Library"), "BlendSceneExport", DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            try
            {
                Directory.CreateDirectory(Path.Combine(work, "textures"));
                EditorUtility.DisplayProgressBar("Blend Scene Export", "Collecting scene…", 0.1f);
                var w = new ExchangeWriter(s, work);
                w.Collect(roots, sceneName);
                w.Write();
                res.warnings.AddRange(w.Warnings);

                EditorUtility.DisplayProgressBar("Blend Scene Export", "Building in Blender…", 0.5f);
                var options = new Dictionary<string, object>
                {
                    { "gnInstanceThreshold", s.gnInstanceThreshold },
                    { "joinTrianglesToQuads", s.joinTrianglesToQuads },
                    { "packTextures", s.packTextures },
                    { "sceneName", sceneName },
                };
                File.WriteAllText(Path.Combine(work, "options.json"), Json.Write(options));
                var args = new List<string> { "--in", work, "--options", Path.Combine(work, "options.json") };
                if (!string.IsNullOrEmpty(res.blendPath)) { args.Add("--blend"); args.Add(res.blendPath); }
                if (!string.IsNullOrEmpty(res.fbxPath)) { args.Add("--fbx"); args.Add(res.fbxPath); args.Add("--fbx-preset"); args.Add(s.fbxPreset == FbxPreset.Unity ? "unity" : "dcc"); }

                var run = BlenderRunner.RunScript(exe, "blendscene_unity_to_blend.py", args, work, BlendSceneProjectSettings.instance.timeoutSeconds);
                if (!run.ok) { res.error = run.error; return res; }
                var st = J.Obj(Json.Parse(File.ReadAllText(Path.Combine(work, "status.json"))));
                foreach (var x in J.Arr(st, "warnings")) res.warnings.Add(x as string);
                res.stats = Json.Write(J.Get(st, "stats"));
                res.ok = true;
            }
            catch (Exception e)
            {
                res.error = e.ToString();
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                if (!BlendSceneProjectSettings.instance.keepTempFiles)
                    try { Directory.Delete(work, true); } catch { /* ignore */ }
            }
            if (res.ok)
            {
                var projectRoot = Path.GetFullPath(".").Replace('\\', '/');
                if ((res.blendPath + res.fbxPath).Replace('\\', '/').Contains(projectRoot + "/Assets/")) AssetDatabase.Refresh();
            }
            return res;
        }

        /// <summary>Objects to export for a scope (top-level selection, or scene roots).</summary>
        public static List<GameObject> GetRoots(ExportScope scope, out string name)
        {
            switch (scope)
            {
                case ExportScope.ActiveScene:
                {
                    var sc = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                    name = sc.name;
                    return sc.GetRootGameObjects().ToList();
                }
                case ExportScope.AllOpenScenes:
                {
                    var list = new List<GameObject>();
                    for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
                    {
                        var sc = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                        if (sc.isLoaded) list.AddRange(sc.GetRootGameObjects());
                    }
                    name = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                    return list;
                }
                default:
                {
                    var sel = Selection.GetFiltered<GameObject>(SelectionMode.TopLevel | SelectionMode.Editable | SelectionMode.Assets).ToList();
                    if (sel.Count == 0) sel = Selection.gameObjects.ToList();
                    name = sel.Count == 1 ? sel[0].name : (sel.Count > 0 ? "Selection" : "");
                    return sel;
                }
            }
        }
    }

    /// <summary>Builds the exchange manifest + binary buffers (Unity space, Unity semantics).</summary>
    sealed class ExchangeWriter
    {
        readonly BlendSceneExportSettings _s;
        readonly string _dir;
        readonly List<byte[]> _chunks = new List<byte[]>();
        long _size;

        readonly List<object> _nodes = new List<object>();
        readonly List<object> _collections = new List<object>();
        readonly Dictionary<GameObject, int> _collectionIndex = new Dictionary<GameObject, int>();
        readonly List<object> _meshes = new List<object>();
        readonly Dictionary<Mesh, int> _meshIndex = new Dictionary<Mesh, int>();
        readonly List<object> _materials = new List<object>();
        readonly Dictionary<Material, int> _materialIndex = new Dictionary<Material, int>();
        readonly List<object> _textures = new List<object>();
        readonly Dictionary<(Texture, bool), int> _textureIndex = new Dictionary<(Texture, bool), int>();
        readonly List<object> _lights = new List<object>();
        readonly List<object> _cameras = new List<object>();
        readonly HashSet<Renderer> _skipRenderers = new HashSet<Renderer>();
        string _sceneName;
        int _defaultMaterial = -1;
        int _skippedSkinned, _skippedEmpty, _skippedHidden;
        readonly List<Mesh> _tempMeshes = new List<Mesh>();

        public readonly List<string> Warnings = new List<string>();

        public ExchangeWriter(BlendSceneExportSettings s, string dir)
        {
            _s = s;
            _dir = dir;
        }

        void Warn(string w)
        {
            if (!Warnings.Contains(w)) Warnings.Add(w);
        }

        // ------------------------------------------------------------ binary
        List<object> Add<T>(T[] data) where T : struct
        {
            var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<T>(data)).ToArray();
            int pad = (int)((16 - _size % 16) % 16);
            if (pad > 0) { _chunks.Add(new byte[pad]); _size += pad; }
            var off = _size;
            _chunks.Add(bytes);
            _size += bytes.Length;
            return new List<object> { off, bytes.LongLength };
        }

        // ------------------------------------------------------------ scene walk
        public void Collect(IList<GameObject> roots, string sceneName)
        {
            _sceneName = sceneName;
            foreach (var r in roots)
                if (r != null) RegisterSkins(r);
            foreach (var r in roots)
            {
                if (r == null) continue;
                int idx = Walk(r, -1, _nodes, EditorUtility.IsPersistent(r)); // prefab asset picked in the Project window
                if (idx >= 0)
                {
                    var n = (Dictionary<string, object>)_nodes[idx];
                    var t = r.transform;
                    if (_s.keepWorldPosition)
                    {
                        n["t"] = V(t.position);
                        n["r"] = Q(t.rotation);
                        n["s"] = V(t.lossyScale);
                    }
                    else
                    {
                        n["t"] = V(Vector3.zero);
                        n["r"] = Q(Quaternion.identity);
                    }
                }
            }
        }

        static List<object> V(Vector3 v) => new List<object> { v.x, v.y, v.z };
        static List<object> Q(Quaternion q) => new List<object> { q.x, q.y, q.z, q.w };

        static bool IsActive(GameObject go, bool inAsset) => inAsset ? go.activeSelf : go.activeInHierarchy;

        readonly Dictionary<Transform, bool> _contentMemo = new Dictionary<Transform, bool>();
        readonly HashSet<Transform> _skinParts = new HashSet<Transform>();
        readonly Dictionary<Transform, bool> _skinMemo = new Dictionary<Transform, bool>();

        /// <summary>Registers skinned meshes and their bones found under a root (scene object or prefab asset).</summary>
        void RegisterSkins(GameObject root)
        {
            foreach (var smr in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                _skinParts.Add(smr.transform);
                if (smr.rootBone != null) _skinParts.Add(smr.rootBone);
                foreach (var b in smr.bones) if (b != null) _skinParts.Add(b);
            }
            _skinMemo.Clear();
        }

        /// <summary>True if the subtree contains a skinned mesh or one of its bones.</summary>
        bool HasSkin(Transform t)
        {
            if (_skinMemo.TryGetValue(t, out var r)) return r;
            r = _skinParts.Contains(t);
            for (int i = 0; !r && i < t.childCount; i++) r = HasSkin(t.GetChild(i));
            _skinMemo[t] = r;
            return r;
        }

        /// <summary>True if the subtree holds something exportable other than skinned meshes.</summary>
        bool HasContent(Transform t, bool inAsset)
        {
            if (_contentMemo.TryGetValue(t, out var r)) return r;
            var go = t.gameObject;
            r = false;
            if (!IsHidden(go) && (_s.includeInactive || IsActive(go, inAsset)))
            {
                var mf = go.GetComponent<MeshFilter>();
                var mr = go.GetComponent<MeshRenderer>();
                var smr = go.GetComponent<SkinnedMeshRenderer>();
                r = (mf != null && mr != null && mf.sharedMesh != null)
                    || (_s.skinnedMeshes != SkinnedExport.Skip && smr != null && smr.sharedMesh != null)
                    || (_s.includeLights && go.GetComponent<Light>() != null)
                    || (_s.includeCameras && go.GetComponent<Camera>() != null)
                    || go.GetComponent<BlendInstancedRenderer>() != null;
                for (int i = 0; !r && i < t.childCount; i++) r = HasContent(t.GetChild(i), inAsset);
            }
            _contentMemo[t] = r;
            return r;
        }

        /// <summary>Editor-only helper objects (e.g. Unity Recorder's "Unity-RecorderSessions"), not part of the level.</summary>
        static bool IsHidden(GameObject go) => (go.hideFlags & (HideFlags.HideInHierarchy | HideFlags.DontSaveInEditor)) != 0;

        static bool HasUserProps(GameObject go)
        {
            var info = go.GetComponent<BlendObjectInfo>();
            return info != null && info.properties.Count > 0;
        }

        bool KeepsSomething(Transform t, bool inAsset)
        {
            if (HasContent(t, inAsset) || HasUserProps(t.gameObject)) return true;
            for (int i = 0; i < t.childCount; i++)
                if (!IsHidden(t.GetChild(i).gameObject) && KeepsSomething(t.GetChild(i), inAsset)) return true;
            return false;
        }

        int Walk(GameObject go, int parent, List<object> nodes, bool inAsset)
        {
            if (IsHidden(go)) { _skippedHidden++; return -1; }
            if (!_s.includeInactive && !IsActive(go, inAsset)) return -1;
            if (_s.skipEmptyObjects && !inAsset && !KeepsSomething(go.transform, inAsset))
            {
                _skippedEmpty++;
                return -1;
            }
            if (_s.skinnedMeshes == SkinnedExport.Skip && HasSkin(go.transform) && !HasContent(go.transform, inAsset))
            {
                _skippedSkinned++;
                return -1; // character rigs: skinned meshes + bones, nothing else to keep
            }
            var tr = go.transform;
            var node = new Dictionary<string, object>
            {
                { "name", go.name },
                { "parent", parent },
                { "t", V(tr.localPosition) },
                { "r", Q(tr.localRotation) },
                { "s", V(tr.localScale) },
                { "active", go.activeSelf },
            };
            nodes.Add(node);
            int index = nodes.Count - 1;

            // Prefab / model instance without overrides -> Blender Collection Instance
            if (_s.prefabsAsCollections && PrefabUtility.IsAnyPrefabInstanceRoot(go) && !PrefabUtility.HasPrefabInstanceAnyOverrides(go, false))
            {
                var src = PrefabUtility.GetCorrespondingObjectFromSource(go);
                if (src != null)
                {
                    node["collection"] = CollectionFor(src);
                    AddProps(go, node);
                    return index;
                }
            }

            var lodGroup = go.GetComponent<LODGroup>();
            if (lodGroup != null && _s.lods == LodExport.LOD0Only)
            {
                var lods = lodGroup.GetLODs();
                for (int i = 1; i < lods.Length; i++)
                    foreach (var r in lods[i].renderers)
                        if (r != null) _skipRenderers.Add(r);
            }

            var mr = go.GetComponent<MeshRenderer>();
            var mf = go.GetComponent<MeshFilter>();
            var smr = go.GetComponent<SkinnedMeshRenderer>();
            if (mr != null && mf != null && mf.sharedMesh != null && !_skipRenderers.Contains(mr) && (mr.enabled || _s.includeInactive))
            {
                int mi = MeshIndex(mf.sharedMesh);
                if (mi >= 0)
                {
                    node["mesh"] = mi;
                    node["materials"] = MaterialIndices(mr.sharedMaterials, mf.sharedMesh.subMeshCount);
                }
            }
            else if (smr != null && smr.sharedMesh != null && !_skipRenderers.Contains(smr) && _s.skinnedMeshes != SkinnedExport.Skip)
            {
                Mesh source = smr.sharedMesh;
                if (_s.skinnedMeshes == SkinnedExport.CurrentPose)
                {
                    source = new Mesh { name = smr.sharedMesh.name + "_Pose" };
                    smr.BakeMesh(source); // renderer-local space, scale left to the transform
                    _tempMeshes.Add(source);
                }
                int mi = MeshIndex(source);
                if (mi >= 0)
                {
                    node["mesh"] = mi;
                    node["materials"] = MaterialIndices(smr.sharedMaterials, source.subMeshCount);
                    Warn(_s.skinnedMeshes == SkinnedExport.CurrentPose
                        ? $"'{go.name}': skinned mesh exported as a static mesh in its current pose."
                        : $"'{go.name}': skinned mesh exported as a static mesh in bind pose (bones not exported).");
                }
            }
            else if (smr != null && _s.skinnedMeshes == SkinnedExport.Skip)
            {
                _skippedSkinned++;
            }
            if (go.GetComponent<Terrain>() != null) Warn($"'{go.name}': terrains are not exported.");

            var light = go.GetComponent<Light>();
            if (_s.includeLights && light != null && (light.enabled || _s.includeInactive))
            {
                node["light"] = _lights.Count;
                _lights.Add(DescribeLight(light));
            }
            var cam = go.GetComponent<Camera>();
            if (_s.includeCameras && cam != null)
            {
                node["camera"] = _cameras.Count;
                _cameras.Add(DescribeCamera(cam));
                if (go.CompareTag("MainCamera")) node["mainCamera"] = true;
            }
            var inst = go.GetComponent<BlendInstancedRenderer>();
            if (inst != null && inst.mesh != null && inst.InstanceCount > 0)
            {
                int mi = MeshIndex(inst.mesh);
                if (mi >= 0)
                {
                    var flat = new float[inst.InstanceCount * 16];
                    for (int i = 0; i < inst.InstanceCount; i++)
                    {
                        var m = inst.localMatrices[i];
                        for (int r = 0; r < 4; r++)
                        for (int c = 0; c < 4; c++)
                            flat[i * 16 + r * 4 + c] = m[r, c]; // row-major
                    }
                    node["instances"] = new List<object>
                    {
                        new Dictionary<string, object>
                        {
                            { "kind", "mesh" }, { "mesh", mi }, { "count", inst.InstanceCount },
                            { "materials", MaterialIndices(inst.materials, inst.mesh.subMeshCount) },
                            { "matrices", Add(flat) },
                        }
                    };
                }
            }
            AddProps(go, node);

            for (int i = 0; i < tr.childCount; i++)
                Walk(tr.GetChild(i).gameObject, index, nodes, inAsset);
            return index;
        }

        int CollectionFor(GameObject prefabRoot)
        {
            if (_collectionIndex.TryGetValue(prefabRoot, out var ci)) return ci;
            var nodes = new List<object>();
            var coll = new Dictionary<string, object> { { "name", prefabRoot.name }, { "nodes", nodes } };
            ci = _collections.Count;
            _collections.Add(coll);
            _collectionIndex[prefabRoot] = ci;
            RegisterSkins(prefabRoot);
            int root = Walk(prefabRoot, -1, nodes, true);
            if (root >= 0)
            {
                var n = (Dictionary<string, object>)nodes[root];
                n["t"] = V(Vector3.zero);
                n["r"] = Q(Quaternion.identity);
                n["s"] = V(Vector3.one); // the instancing empty carries the prefab root transform
            }
            return ci;
        }

        void AddProps(GameObject go, Dictionary<string, object> node)
        {
            var props = new Dictionary<string, object>();
            var info = go.GetComponent<BlendObjectInfo>();
            if (info != null)
            {
                foreach (var p in info.properties)
                {
                    try { props[p.key] = Json.Parse(p.json); }
                    catch { props[p.key] = p.json; }
                }
            }
            if (!go.CompareTag("Untagged")) props["unity_tag"] = go.tag;
            if (go.layer != 0) props["unity_layer"] = LayerMask.LayerToName(go.layer);
            if (GameObjectUtility.GetStaticEditorFlags(go) != 0) props["unity_static"] = 1;
            if (props.Count > 0) node["props"] = props;
        }

        // ------------------------------------------------------------ meshes
        int MeshIndex(Mesh mesh)
        {
            if (_meshIndex.TryGetValue(mesh, out var idx)) return idx;
            idx = -1;
            try
            {
                var md = DescribeMesh(mesh);
                if (md != null)
                {
                    idx = _meshes.Count;
                    _meshes.Add(md);
                }
            }
            catch (Exception e)
            {
                Warn($"Mesh '{mesh.name}' could not be read: {e.Message}");
            }
            _meshIndex[mesh] = idx;
            return idx;
        }

        Dictionary<string, object> DescribeMesh(Mesh mesh)
        {
            var verts = mesh.vertices;
            if (verts.Length == 0) return null;
            var streams = new Dictionary<string, object>
            {
                { "position", new Dictionary<string, object> { { "components", 3 }, { "data", Add(verts) } } },
            };
            var normals = mesh.normals;
            if (normals.Length == verts.Length)
                streams["normal"] = new Dictionary<string, object> { { "components", 3 }, { "data", Add(normals) } };
            if (mesh.HasVertexAttribute(VertexAttribute.Color))
            {
                var colors = mesh.colors;
                if (colors.Length == verts.Length)
                    streams["color"] = new Dictionary<string, object> { { "components", 4 }, { "name", "Col" }, { "data", Add(colors) } };
            }
            var uvNames = new List<object>();
            var uvList = new List<Vector4>();
            for (int ch = 0; ch < 8; ch++)
            {
                if (!mesh.HasVertexAttribute(VertexAttribute.TexCoord0 + ch)) continue;
                int dim = mesh.GetVertexAttributeDimension(VertexAttribute.TexCoord0 + ch);
                mesh.GetUVs(ch, uvList);
                if (uvList.Count != verts.Length) continue;
                if (dim <= 2)
                {
                    var uv2 = new Vector2[uvList.Count];
                    for (int i = 0; i < uv2.Length; i++) uv2[i] = new Vector2(uvList[i].x, uvList[i].y);
                    streams["uv" + ch] = new Dictionary<string, object> { { "components", 2 }, { "data", Add(uv2) } };
                }
                else
                {
                    streams["uv" + ch] = new Dictionary<string, object> { { "components", 4 }, { "data", Add(uvList.ToArray()) } };
                }
                uvNames.Add(ch == 0 ? "UVMap" : "UVMap" + ch);
            }

            var all = new List<uint>();
            var subs = new List<object>();
            for (int s = 0; s < mesh.subMeshCount; s++)
            {
                int start = all.Count;
                var topo = mesh.GetTopology(s);
                var idx = mesh.GetIndices(s);
                if (topo == MeshTopology.Triangles)
                {
                    foreach (var i in idx) all.Add((uint)i);
                }
                else if (topo == MeshTopology.Quads)
                {
                    for (int q = 0; q + 3 < idx.Length; q += 4)
                    {
                        all.Add((uint)idx[q]); all.Add((uint)idx[q + 1]); all.Add((uint)idx[q + 2]);
                        all.Add((uint)idx[q]); all.Add((uint)idx[q + 2]); all.Add((uint)idx[q + 3]);
                    }
                }
                else
                {
                    Warn($"Mesh '{mesh.name}': submesh {s} uses {topo} topology, skipped.");
                }
                subs.Add(new Dictionary<string, object> { { "start", start }, { "count", all.Count - start } });
            }
            if (mesh.blendShapeCount > 0) Warn($"Mesh '{mesh.name}': {mesh.blendShapeCount} blend shapes not exported.");
            return new Dictionary<string, object>
            {
                { "name", mesh.name },
                { "vertexCount", verts.Length },
                { "indexFormat", 32 },
                { "indices", Add(all.ToArray()) },
                { "submeshCount", mesh.subMeshCount },
                { "submeshes", subs },
                { "streams", streams },
                { "uvNames", uvNames },
            };
        }

        // ------------------------------------------------------------ materials
        List<object> MaterialIndices(Material[] mats, int submeshCount)
        {
            var list = new List<object>();
            for (int i = 0; i < Math.Max(1, submeshCount); i++)
            {
                var m = mats != null && mats.Length > 0 ? mats[Math.Min(i, mats.Length - 1)] : null;
                list.Add(MaterialIndex(m));
            }
            return list;
        }

        int MaterialIndex(Material m)
        {
            if (m == null || !_s.includeMaterials)
            {
                if (_defaultMaterial < 0)
                {
                    _defaultMaterial = _materials.Count;
                    _materials.Add(new Dictionary<string, object>
                    {
                        { "name", m != null ? m.name : "Default" }, { "baseColor", new List<object> { 0.8f, 0.8f, 0.8f, 1f } },
                        { "metallic", 0f }, { "smoothness", 0.5f }, { "maps", new Dictionary<string, object>() },
                    });
                }
                return _defaultMaterial;
            }
            if (_materialIndex.TryGetValue(m, out var idx)) return idx;
            idx = _materials.Count;
            _materials.Add(DescribeMaterial(m));
            _materialIndex[m] = idx;
            return idx;
        }

        static string FirstProp(Material m, params string[] names) => names.FirstOrDefault(m.HasProperty);

        static List<object> ColorList(Color c) => new List<object> { c.r, c.g, c.b, c.a };

        Dictionary<string, object> DescribeWithProfile(Material m, ShaderProfile p)
        {
            var maps = new Dictionary<string, object>();
            var notes = new List<object>();
            var d = new Dictionary<string, object>
            {
                { "name", m.name }, { "shader", m.shader.name }, { "maps", maps }, { "notes", notes },
                { "valuesMultiply", p.valuesMultiplyMaps }, { "smoothnessSource", "none" },
            };
            bool Has(string prop) => !string.IsNullOrEmpty(prop) && m.HasProperty(prop);
            Texture TexOf(string prop) => Has(prop) ? m.GetTexture(prop) : null;
            float F(string prop, float def) => Has(prop) ? m.GetFloat(prop) : def;

            var bc = Has(p.baseColor) ? m.GetColor(p.baseColor) : Color.white;
            var lin = bc.linear;
            d["baseColor"] = new List<object> { lin.r, lin.g, lin.b, bc.a };
            if (TexOf(p.baseMap) != null)
            {
                int ti = TextureIndex(TexOf(p.baseMap), false, p.pointSampling);
                if (ti >= 0) maps["base"] = ti;
                var sc = m.GetTextureScale(p.baseMap);
                var of = m.GetTextureOffset(p.baseMap);
                d["tilingOffset"] = new List<object> { sc.x, sc.y, of.x, of.y };
            }

            float metallic = F(p.metallic, 0f), smoothness = F(p.smoothness, 0.5f);
            var mt = TexOf(p.metallicMap);
            if (mt != null)
            {
                int ti = TextureIndex(mt, true, p.pointSampling);
                if (ti >= 0) d["metallicMap"] = new Dictionary<string, object> { { "texture", ti }, { "channel", p.metallicChannel.ToString() } };
            }
            else if (p.mapsDefaultBlack && Has(p.metallicMap) && p.valuesMultiplyMaps) metallic = 0f;
            var st = TexOf(p.smoothnessMap);
            if (st != null)
            {
                int ti = TextureIndex(st, true, p.pointSampling);
                if (ti >= 0) d["smoothnessMap"] = new Dictionary<string, object> { { "texture", ti }, { "channel", p.smoothnessChannel.ToString() } };
            }
            else if (p.mapsDefaultBlack && Has(p.smoothnessMap) && p.valuesMultiplyMaps) smoothness = 0f;
            d["metallic"] = metallic;
            d["smoothness"] = smoothness;

            var nt = TexOf(p.normalMap);
            if (nt != null)
            {
                int ti = NormalTextureIndex(nt);
                if (ti >= 0) maps["normal"] = ti;
                d["normalScale"] = F(p.normalScale, 1f);
            }

            var e = Has(p.emissionColor) ? m.GetColor(p.emissionColor) : (TexOf(p.emissionMap) != null ? Color.white : Color.black);
            float k = F(p.emissionIntensity, 1f);
            d["emission"] = new List<object> { e.r * k, e.g * k, e.b * k };
            var et = TexOf(p.emissionMap);
            if (et != null)
            {
                int ti = TextureIndex(et, false, p.pointSampling);
                if (ti >= 0) maps["emission"] = ti;
            }

            d["blend"] = p.alwaysAlphaClip ? "clip" : "opaque";
            d["alphaCutoff"] = F(p.alphaCutoff, 0.5f);
            d["doubleSided"] = Has(p.cull) && m.GetFloat(p.cull) < 0.5f;
            if (p.supportsVertexColor) { d["vertexColor"] = true; d["vertexColorLayer"] = "Col"; }

            if (p.passThroughOtherProperties)
            {
                var mapped = p.MappedProperties();
                var props = new Dictionary<string, object>();
                var sh = m.shader;
                for (int i = 0; i < sh.GetPropertyCount(); i++)
                {
                    string n = sh.GetPropertyName(i);
                    if (mapped.Contains(n) || (sh.GetPropertyFlags(i) & ShaderPropertyFlags.HideInInspector) != 0) continue;
                    switch (sh.GetPropertyType(i))
                    {
                        case ShaderPropertyType.Float:
                        case ShaderPropertyType.Range: props[n] = m.GetFloat(n); break;
                        case ShaderPropertyType.Int: props[n] = m.GetInteger(n); break;
                        case ShaderPropertyType.Vector:
                        {
                            var v = m.GetVector(n);
                            props[n] = new List<object> { v.x, v.y, v.z, v.w };
                            break;
                        }
                        case ShaderPropertyType.Color: props[n] = ColorList(m.GetColor(n)); break;
                        case ShaderPropertyType.Texture:
                            if (m.GetTexture(n) != null) notes.Add($"texture '{n}' not mapped to Blender");
                            break;
                    }
                }
                if (props.Count > 0) d["props"] = props;
            }
            return d;
        }

        Dictionary<string, object> DescribeMaterial(Material m)
        {
            var d = DescribeMaterialCore(m);
            // original asset, so 'Search and Remap' on re-import can find exactly this material
            var path = AssetDatabase.GetAssetPath(m);
            if (!string.IsNullOrEmpty(path) && path.EndsWith(".mat", System.StringComparison.OrdinalIgnoreCase))
                d["asset"] = AssetDatabase.AssetPathToGUID(path);
            return d;
        }

        Dictionary<string, object> DescribeMaterialCore(Material m)
        {
            var profile = ShaderProfiles.ForShader(m.shader);
            if (profile != null) return DescribeWithProfile(m, profile);
            string shader = m.shader != null ? m.shader.name : "";
            bool hdrp = shader.StartsWith("HDRP/");
            var notes = new List<object>();
            var maps = new Dictionary<string, object>();
            var d = new Dictionary<string, object> { { "name", m.name }, { "shader", shader }, { "maps", maps }, { "notes", notes } };

            var colProp = FirstProp(m, "_BaseColor", "_Color");
            var bc = colProp != null ? m.GetColor(colProp) : Color.white;
            var lin = bc.linear;
            d["baseColor"] = new List<object> { lin.r, lin.g, lin.b, bc.a };

            var baseProp = FirstProp(m, "_BaseMap", "_BaseColorMap", "_MainTex");
            if (baseProp != null && m.GetTexture(baseProp) != null)
            {
                int ti = TextureIndex(m.GetTexture(baseProp), false);
                if (ti >= 0) maps["base"] = ti;
                var sc = m.GetTextureScale(baseProp);
                var of = m.GetTextureOffset(baseProp);
                d["tilingOffset"] = new List<object> { sc.x, sc.y, of.x, of.y };
            }

            d["metallic"] = m.HasProperty("_Metallic") ? m.GetFloat("_Metallic") : 0f;
            var smoothProp = FirstProp(m, "_Smoothness", "_Glossiness");
            d["smoothness"] = smoothProp != null ? m.GetFloat(smoothProp) : 0.5f;

            var maskProp = hdrp ? FirstProp(m, "_MaskMap") : FirstProp(m, "_MetallicGlossMap");
            bool albedoAlphaSmooth = m.HasProperty("_SmoothnessTextureChannel") && m.GetFloat("_SmoothnessTextureChannel") > 0.5f;
            d["smoothnessSource"] = albedoAlphaSmooth ? "albedo_alpha" : "none";
            if (maskProp != null && m.GetTexture(maskProp) != null)
            {
                int ti = TextureIndex(m.GetTexture(maskProp), true);
                if (ti >= 0)
                {
                    maps["mask"] = ti;
                    if (!albedoAlphaSmooth) d["smoothnessSource"] = "mask_alpha";
                }
            }

            var nProp = FirstProp(m, "_BumpMap", "_NormalMap");
            if (nProp != null && m.GetTexture(nProp) != null)
            {
                int ti = NormalTextureIndex(m.GetTexture(nProp));
                if (ti >= 0) maps["normal"] = ti;
                var scaleProp = FirstProp(m, "_BumpScale", "_NormalScale");
                d["normalScale"] = scaleProp != null ? m.GetFloat(scaleProp) : 1f;
            }

            bool emissive = hdrp || m.IsKeywordEnabled("_EMISSION");
            var eProp = FirstProp(m, "_EmissionColor", "_EmissiveColor");
            if (emissive && eProp != null)
            {
                var e = m.GetColor(eProp); // HDR colors are stored linear
                d["emission"] = new List<object> { e.r, e.g, e.b };
                var emProp = FirstProp(m, "_EmissionMap", "_EmissiveColorMap");
                if (emProp != null && m.GetTexture(emProp) != null)
                {
                    int ti = TextureIndex(m.GetTexture(emProp), false);
                    if (ti >= 0) maps["emission"] = ti;
                }
            }
            if (FirstProp(m, "_OcclusionMap") != null && m.GetTexture("_OcclusionMap") != null) notes.Add("occlusion map not exported");

            string blend = "opaque";
            if (hdrp)
            {
                if (m.HasProperty("_SurfaceType") && m.GetFloat("_SurfaceType") > 0.5f) blend = "blend";
                else if (m.HasProperty("_AlphaCutoffEnable") && m.GetFloat("_AlphaCutoffEnable") > 0.5f) blend = "clip";
            }
            else if (m.HasProperty("_Surface"))
            {
                if (m.GetFloat("_Surface") > 0.5f) blend = "blend";
                else if (m.HasProperty("_AlphaClip") && m.GetFloat("_AlphaClip") > 0.5f) blend = "clip";
            }
            else if (m.HasProperty("_Mode"))
            {
                float mode = m.GetFloat("_Mode");
                blend = mode > 1.5f ? "blend" : (mode > 0.5f ? "clip" : "opaque");
            }
            d["blend"] = blend;
            var cutProp = FirstProp(m, "_Cutoff", "_AlphaCutoff");
            d["alphaCutoff"] = cutProp != null ? m.GetFloat(cutProp) : 0.5f;
            bool doubleSided = (m.HasProperty("_Cull") && m.GetFloat("_Cull") < 0.5f) ||
                               (m.HasProperty("_DoubleSidedEnable") && m.GetFloat("_DoubleSidedEnable") > 0.5f);
            d["doubleSided"] = doubleSided;
            if (shader == MaterialFactory.VertexColorShaderName)
            {
                d["vertexColor"] = true;
                d["vertexColorLayer"] = "Col";
            }
            if (baseProp == null && colProp == null) notes.Add($"shader '{shader}' not recognised, defaults used");
            return d;
        }

        // ------------------------------------------------------------ textures
        static readonly string[] CopyableExt = { ".png", ".jpg", ".jpeg", ".tga", ".exr", ".hdr", ".bmp" };

        int TextureIndex(Texture tex, bool dataTexture, bool forcePoint = false)
        {
            int i = TextureIndexImpl(tex, false, dataTexture);
            if (forcePoint && i >= 0) ((Dictionary<string, object>)_textures[i])["filter"] = "point";
            return i;
        }

        int NormalTextureIndex(Texture tex) => TextureIndexImpl(tex, true, true);

        int TextureIndexImpl(Texture tex, bool normal, bool dataTexture)
        {
            if (tex == null) return -1;
            if (_textureIndex.TryGetValue((tex, normal), out var idx)) return idx;
            idx = -1;
            try
            {
                if (!(tex is Texture2D t2d))
                {
                    Warn($"Texture '{tex.name}' is not a 2D texture, skipped.");
                }
                else
                {
                    string path = AssetDatabase.GetAssetPath(tex);
                    var importer = string.IsNullOrEmpty(path) ? null : AssetImporter.GetAtPath(path) as TextureImporter;
                    string ext = Path.GetExtension(path ?? "").ToLowerInvariant();
                    bool srgb = !dataTexture && tex.isDataSRGB;
                    string fileName = $"{_textures.Count:000}_{Safe(tex.name)}";
                    bool copy = importer != null && CopyableExt.Contains(ext) && AssetDatabase.IsMainAsset(tex)
                                && !(normal && (importer.convertToNormalmap || importer.flipGreenChannel));
                    if (copy)
                    {
                        fileName += ext;
                        File.Copy(Path.GetFullPath(path), Path.Combine(_dir, "textures", fileName), true);
                    }
                    else
                    {
                        fileName += ".png";
                        File.WriteAllBytes(Path.Combine(_dir, "textures", fileName), ReadBack(t2d, srgb, normal));
                    }
                    idx = _textures.Count;
                    _textures.Add(new Dictionary<string, object>
                    {
                        { "name", tex.name },
                        { "file", "textures/" + fileName },
                        { "srgb", srgb },
                        { "normal", normal },
                        { "filter", tex.filterMode == FilterMode.Point ? "point" : "bilinear" },
                        { "wrap", tex.wrapMode == TextureWrapMode.Clamp ? "clamp" : tex.wrapMode == TextureWrapMode.Mirror ? "mirror" : "repeat" },
                        { "width", tex.width }, { "height", tex.height },
                    });
                }
            }
            catch (Exception e)
            {
                Warn($"Texture '{tex.name}' could not be exported: {e.Message}");
            }
            _textureIndex[(tex, normal)] = idx;
            return idx;
        }

        static string Safe(string s)
        {
            var chars = s.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_').ToArray();
            var r = new string(chars);
            return r.Length > 60 ? r.Substring(0, 60) : r;
        }

        /// <summary>GPU read-back: works for compressed / non-readable textures and sub-assets.</summary>
        static byte[] ReadBack(Texture2D tex, bool srgb, bool normal)
        {
            int w = tex.width, h = tex.height;
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, srgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
            var prev = RenderTexture.active;
            try
            {
                Graphics.Blit(tex, rt);
                RenderTexture.active = rt;
                var copy = new Texture2D(w, h, TextureFormat.RGBA32, false, !srgb);
                copy.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                copy.Apply();
                if (normal)
                {
                    // Unity normal maps may be stored as BC5 (RG) or DXT5nm (AG): x = r * a, y = g, z rebuilt
                    var px = copy.GetPixels32();
                    for (int i = 0; i < px.Length; i++)
                    {
                        float x = (px[i].r / 255f) * (px[i].a / 255f) * 2f - 1f;
                        float y = px[i].g / 255f * 2f - 1f;
                        float z = Mathf.Sqrt(Mathf.Max(0f, 1f - x * x - y * y));
                        px[i] = new Color32((byte)Mathf.RoundToInt((x * 0.5f + 0.5f) * 255f), (byte)Mathf.RoundToInt((y * 0.5f + 0.5f) * 255f),
                            (byte)Mathf.RoundToInt((z * 0.5f + 0.5f) * 255f), 255);
                    }
                    copy.SetPixels32(px);
                    copy.Apply();
                }
                var png = copy.EncodeToPNG();
                Object.DestroyImmediate(copy);
                return png;
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        // ------------------------------------------------------------ lights / cameras
        Dictionary<string, object> DescribeLight(Light l)
        {
            var col = l.color.linear;
            if (l.useColorTemperature && GraphicsSettings.lightsUseColorTemperature)
            {
                var k = Mathf.CorrelatedColorTemperatureToRGB(l.colorTemperature);
                col = new Color(col.r * k.r, col.g * k.g, col.b * k.b, 1f);
            }
            string type;
            switch (l.type)
            {
                case LightType.Directional: type = "Directional"; break;
                case LightType.Spot: type = "Spot"; break;
                case LightType.Rectangle: type = "Rectangle"; break;
                case LightType.Disc: type = "Disc"; break;
                default: type = "Point"; break;
            }
            float intensity = l.intensity;
            string unit = "unitless";
            if (MaterialFactory.DetectPipeline() == PipelineKind.HDRP)
            {
                unit = "lumen";
                var p = typeof(Light).GetProperty("lightUnit");
                if (p != null)
                {
                    var u = p.GetValue(l)?.ToString() ?? "Lumen";
                    unit = u == "Lux" ? "lux" : u == "Candela" ? "candela" : u == "Ev100" ? "ev100" : "lumen";
                }
                else if (type == "Directional") unit = "lux";
            }
            else if (!GraphicsSettings.lightsUseLinearIntensity)
            {
                intensity = Mathf.GammaToLinearSpace(intensity);
            }
            var d = new Dictionary<string, object>
            {
                { "name", l.name }, { "type", type }, { "color", new List<object> { col.r, col.g, col.b } },
                { "intensity", intensity }, { "unit", unit }, { "shadows", l.shadows != LightShadows.None },
                { "range", (type == "Point" || type == "Spot") ? l.range : 0f },
            };
            if (type == "Spot")
            {
                d["spotAngle"] = l.spotAngle;
                d["innerSpotAngle"] = l.innerSpotAngle;
            }
            if (type == "Rectangle" || type == "Disc")
                d["areaSize"] = new List<object> { l.areaSize.x, l.areaSize.y };
            return d;
        }

        static Dictionary<string, object> DescribeCamera(Camera c)
        {
            float aspect = c.aspect > 0.01f && c.aspect < 100f ? c.aspect : 16f / 9f;
            return new Dictionary<string, object>
            {
                { "name", c.name },
                { "orthographic", c.orthographic },
                { "orthoSize", c.orthographicSize },
                { "fieldOfView", c.fieldOfView },
                { "physical", c.usePhysicalProperties },
                { "focalLength", c.focalLength },
                { "sensor", new List<object> { c.sensorSize.x, c.sensorSize.y } },
                { "gateFit", c.gateFit == Camera.GateFitMode.Vertical ? "Vertical" : "Horizontal" },
                { "lensShift", new List<object> { c.lensShift.x, c.lensShift.y } },
                { "near", c.nearClipPlane },
                { "far", c.farClipPlane },
                { "aspect", aspect },
            };
        }

        // ------------------------------------------------------------ write
        public void Write()
        {
            if (_skippedEmpty > 0) Warn($"{_skippedEmpty} empty object(s) left out (Skip Empty Objects).");
            if (_skippedHidden > 0) Warn($"{_skippedHidden} hidden editor object(s) left out (e.g. Unity-RecorderSessions).");
            if (_skippedSkinned > 0) Warn($"{_skippedSkinned} skinned mesh object(s)/rig(s) skipped (Skinned Meshes = Skip).");
            foreach (var tm in _tempMeshes) Object.DestroyImmediate(tm);
            using (var fs = File.Create(Path.Combine(_dir, "data.bin")))
                foreach (var c in _chunks) fs.Write(c, 0, c.Length);
            var manifest = new Dictionary<string, object>
            {
                { "format", 1 },
                { "direction", "unity-to-blender" },
                { "unity", Application.unityVersion },
                { "scene", _sceneName ?? "Unity" },
                { "rootName", string.IsNullOrEmpty(_sceneName) ? "Unity Export" : _sceneName },
                { "nodes", _nodes },
                { "collections", _collections },
                { "meshes", _meshes },
                { "materials", _materials },
                { "textures", _textures },
                { "lights", _lights },
                { "cameras", _cameras },
                { "warnings", Warnings.Cast<object>().ToList() },
            };
            File.WriteAllText(Path.Combine(_dir, "manifest.json"), Json.Write(manifest));
        }
    }
}
