using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace BlendScene.Editor
{
    /// <summary>Turns the exporter output (manifest + binary buffers) into Unity objects.</summary>
    public sealed class SceneBuilder
    {
        readonly AssetImportContext _ctx;
        readonly BlendSceneImporter _s;
        readonly Dictionary<string, object> _m;
        readonly byte[] _bin;
        readonly string _dir;

        readonly List<Mesh> _meshes = new List<Mesh>();
        readonly List<Material> _materials = new List<Material>();
        readonly List<Texture2D> _textures = new List<Texture2D>();
        readonly List<Dictionary<string, object>> _lights = new List<Dictionary<string, object>>();
        readonly List<GameObject> _nodes = new List<GameObject>();
        readonly HashSet<string> _usedIds = new HashSet<string>();
        readonly Dictionary<string, Object> _remaps = new Dictionary<string, Object>();
        MaterialFactory _matFactory;
        float _scale = 1f;
        Material _defaultMaterial;

        public BlendSceneInfo Info { get; }
        public IReadOnlyList<GameObject> Nodes => _nodes;

        public SceneBuilder(AssetImportContext ctx, BlendSceneImporter settings, Dictionary<string, object> manifest, byte[] bin, string dir)
        {
            _ctx = ctx;
            _s = settings;
            _m = manifest;
            _bin = bin;
            _dir = dir;
            Info = ScriptableObject.CreateInstance<BlendSceneInfo>();
            Info.name = "Import Report";
        }

        string UniqueId(string id)
        {
            var u = id;
            int i = 1;
            while (!_usedIds.Add(u)) u = id + "#" + (i++);
            return u;
        }

        // ---------------------------------------------------------------- build
        public GameObject Build()
        {
            if (J.I(_m, "format") != 1)
                Info.warnings.Add("Unknown manifest format " + J.I(_m, "format") + "; importer may need an update.");

            Info.blenderVersion = J.Str(_m, "blender");
            Info.exporterVersion = J.Str(_m, "exporter");
            Info.sourceFile = J.Str(_m, "file");
            Info.sceneName = J.Str(_m, "scene");
            foreach (var h in J.Arr(_m, "hierarchy"))
            {
                var o = J.Obj(h);
                if (o == null) continue;
                Info.hierarchy.Add(new BlendSceneInfo.HierarchyEntry
                {
                    id = J.Str(o, "id"), name = J.Str(o, "name"), parent = J.Str(o, "parent"), type = J.Str(o, "type"),
                    content = J.B(o, "content", true), skipped = J.B(o, "skipped", false),
                });
            }
            var filtered = J.Obj(_m, "filtered");
            if (filtered != null)
            {
                Info.excludedCount = J.I(filtered, "excluded");
                Info.emptySkippedCount = J.I(filtered, "empty");
            }
            Info.frame = J.I(_m, "frame");
            Info.scenes = J.Arr(_m, "scenes").Select(x => x as string).ToArray();
            foreach (var w in J.Arr(_m, "warnings")) Info.warnings.Add(w as string);
            ReadGNParams();

            _scale = Mathf.Max(1e-6f, _s.scaleFactor) * (_s.applyUnitScale ? Mathf.Max(1e-6f, J.F(_m, "unitScale", 1f)) : 1f);

            foreach (var kv in _s.GetExternalObjectMap())
                if (kv.Value != null && kv.Key.type == typeof(Material)) _remaps[kv.Key.name] = kv.Value;

            _matFactory = new MaterialFactory(_ctx, _s.vertexColorShader);
            if (_s.importMaterials) BuildTextures();
            BuildMaterials();
            Info.warnings.AddRange(_matFactory.Warnings);
            BuildMeshes();
            _lights.AddRange(J.Arr(_m, "lights").Select(J.Obj));

            var root = new GameObject(Path.GetFileNameWithoutExtension(_ctx.assetPath));
            if (Math.Abs(_scale - 1f) > 1e-6f) root.transform.localScale = Vector3.one * _scale;

            foreach (var nObj in J.Arr(_m, "nodes"))
                BuildNode(J.Obj(nObj), root);

            _ctx.AddObjectToAsset("root", root);
            _ctx.SetMainObject(root);
            _ctx.AddObjectToAsset("info", Info);

            Info.nodeCount = _nodes.Count;
            Info.meshCount = _meshes.Count(x => x != null);
            Info.materialCount = _materials.Count;
            Info.textureCount = _textures.Count(x => x != null);
            Info.lightCount = _lights.Count;
            Info.cameraCount = J.Arr(_m, "cameras").Count;
            return root;
        }

        void ReadGNParams()
        {
            foreach (var po in J.Arr(_m, "gnParams"))
            {
                var p = J.Obj(po);
                var g = new BlendSceneInfo.GNParam
                {
                    objectName = J.Str(p, "object"),
                    modifierName = J.Str(p, "modifier"),
                    identifier = J.Str(p, "identifier"),
                    displayName = J.Str(p, "name"),
                    description = J.Str(p, "description"),
                    type = J.Str(p, "type"),
                };
                var v = J.Get(p, "value");
                switch (g.type)
                {
                    case "float": g.floatValue = (float)J.Num(v); break;
                    case "int": g.intValue = (int)Math.Round(J.Num(v)); break;
                    case "bool": g.boolValue = v is bool b ? b : J.Num(v) != 0; break;
                    case "string":
                    case "enum": g.stringValue = v as string ?? (v?.ToString() ?? ""); break;
                    case "vector":
                    case "color":
                        var f = J.Floats(v);
                        g.components = Mathf.Clamp(f.Length, 1, 4);
                        var vec = Vector4.zero;
                        for (int i = 0; i < g.components; i++) vec[i] = f[i];
                        g.vectorValue = vec;
                        break;
                }
                if (J.Has(p, "min") && J.Has(p, "max"))
                {
                    double mn = J.Num(J.Get(p, "min")), mx = J.Num(J.Get(p, "max"));
                    if (J.Get(p, "min") is List<object> lm && lm.Count > 0) mn = J.Num(lm[0]);
                    if (J.Get(p, "max") is List<object> lx && lx.Count > 0) mx = J.Num(lx[0]);
                    if (mx > mn && mx - mn < 1e9) { g.hasRange = true; g.min = (float)mn; g.max = (float)mx; }
                }
                var opts = J.Arr(p, "options");
                g.options = opts.Select(o => J.Str(new Dictionary<string, object> { { "v", J.Arr(o).FirstOrDefault() } }, "v")).ToArray();
                g.optionNames = opts.Select(o => J.Arr(o).Skip(1).FirstOrDefault() as string ?? "").ToArray();
                Info.gnParams.Add(g);
            }
        }

        // ---------------------------------------------------------------- buffers
        T[] Read<T>(object refObj) where T : struct
        {
            var (off, len) = J.Ref(refObj);
            if (len <= 0) return new T[0];
            if (off < 0 || off + len > _bin.Length) throw new InvalidDataException("Buffer reference out of range");
            return MemoryMarshal.Cast<byte, T>(new ReadOnlySpan<byte>(_bin, off, len)).ToArray();
        }

        // ---------------------------------------------------------------- textures
        void BuildTextures()
        {
            int i = 0;
            foreach (var tObj in J.Arr(_m, "textures"))
            {
                var t = J.Obj(tObj);
                Texture2D tex = null;
                try
                {
                    var path = Path.Combine(_dir, J.Str(t, "file"));
                    bool srgb = J.B(t, "srgb");
                    bool normal = J.B(t, "normal");
                    tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, !srgb) { name = J.Str(t, "name") };
                    if (!tex.LoadImage(File.ReadAllBytes(path), false))
                        throw new Exception("unsupported image data");
                    switch (J.Str(t, "wrap"))
                    {
                        case "clamp": tex.wrapMode = TextureWrapMode.Clamp; break;
                        case "mirror": tex.wrapMode = TextureWrapMode.Mirror; break;
                        default: tex.wrapMode = TextureWrapMode.Repeat; break;
                    }
                    tex.filterMode = J.Str(t, "filter") == "point" ? FilterMode.Point : FilterMode.Trilinear;
                    tex.anisoLevel = 4;
                    tex.Apply(true, false);
                    if (_s.compressTextures) TextureCompression.Compress(tex, _ctx.selectedBuildTarget, normal, HasAlpha(tex));
                    var so = new SerializedObject(tex); // keep pixels on the GPU only (no CPU copy in builds)
                    var readable = so.FindProperty("m_IsReadable");
                    if (readable != null) { readable.boolValue = false; so.ApplyModifiedPropertiesWithoutUndo(); }
                    _ctx.AddObjectToAsset(UniqueId("tex/" + J.Str(t, "file")), tex);
                }
                catch (Exception e)
                {
                    Info.warnings.Add($"Texture '{J.Str(t, "name")}' failed: {e.Message}");
                    if (tex != null) Object.DestroyImmediate(tex);
                    tex = null;
                }
                _textures.Add(tex);
                i++;
            }
        }

        static bool HasAlpha(Texture2D t)
        {
            if (t.format == TextureFormat.RGB24) return false;
            try
            {
                var px = t.GetPixels32(Mathf.Min(2, t.mipmapCount - 1));
                foreach (var p in px) if (p.a < 250) return true;
            }
            catch { return true; }
            return false;
        }

        // ---------------------------------------------------------------- materials
        void BuildMaterials()
        {
            foreach (var mObj in J.Arr(_m, "materials"))
            {
                var md = J.Obj(mObj);
                var name = J.Str(md, "name", "Material");
                Info.materialNames.Add(name);
                Info.materialAssetGuids.Add(J.Str(md, "unityMaterial", ""));
                if (_remaps.TryGetValue(name, out var remap) && remap is Material rm)
                {
                    _materials.Add(rm);
                    continue;
                }
                if (!_s.importMaterials)
                {
                    _materials.Add(DefaultMaterial());
                    continue;
                }
                Material mat = null;
                var profile = ProfileFor(md);
                if (profile != null)
                    mat = _matFactory.CreateWithProfile(md, profile, _textures, DerivedChannelTexture, WhiteTexture);
                if (mat == null)
                {
                    mat = _matFactory.Create(md, _textures);
                    _matFactory.ApplyPassThrough(mat, J.Obj(md, "props"));
                }
                foreach (var note in J.Arr(md, "notes"))
                    Info.warnings.Add($"Material '{name}': {note}");
                _ctx.AddObjectToAsset(UniqueId("mat/" + name), mat);
                _materials.Add(mat);
            }
        }

        /// <summary>Blender 'unity_shader' custom property > importer setting > Project Settings default.</summary>
        ShaderProfile ProfileFor(Dictionary<string, object> md)
        {
            string choice = J.Str(md, "unityShader", "");
            if (string.IsNullOrEmpty(choice)) choice = _s.materialShader;
            if (string.IsNullOrEmpty(choice)) choice = BlendSceneProjectSettings.instance.defaultImportShader;
            if (string.IsNullOrEmpty(choice) || choice == ShaderProfiles.PipelineLit) return null;
            var p = ShaderProfiles.Find(choice);
            if (p != null) return p;
            // An unprofiled shader named in Blender: use it with URP Lit property names, unless it is a built-in pipeline shader
            if (choice.StartsWith("Universal Render Pipeline/") || choice.StartsWith("HDRP/") || choice == "Standard" || choice == MaterialFactory.VertexColorShaderName)
                return null;
            var sh = Shader.Find(choice);
            if (sh == null)
            {
                Info.warnings.Add($"Shader '{choice}' (from 'unity_shader') not found, pipeline Lit used.");
                return null;
            }
            return new ShaderProfile { shader = sh, shaderName = choice, metallic = "_Metallic", smoothness = "_Smoothness", metallicMap = "_MetallicGlossMap", smoothnessMap = "_MetallicGlossMap", valuesMultiplyMaps = false, emissionMap = "_EmissionMap", emissionColor = "_EmissionColor" };
        }

        readonly Dictionary<(int, TexChannel, TexChannel), Texture2D> _derived = new Dictionary<(int, TexChannel, TexChannel), Texture2D>();
        Texture2D _white;

        /// <summary>Copies one channel of an imported texture into RGB+A so a shader reading another channel gets it.</summary>
        Texture2D DerivedChannelTexture(int texIndex, TexChannel from, TexChannel to)
        {
            if (_derived.TryGetValue((texIndex, from, to), out var t)) return t;
            var td = J.Obj(J.Arr(_m, "textures")[texIndex]);
            var src = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
            src.LoadImage(File.ReadAllBytes(Path.Combine(_dir, J.Str(td, "file"))), false);
            var px = src.GetPixels32();
            for (int i = 0; i < px.Length; i++)
            {
                byte v = from == TexChannel.R ? px[i].r : from == TexChannel.G ? px[i].g : from == TexChannel.B ? px[i].b : px[i].a;
                px[i] = new Color32(v, v, v, v);
            }
            t = new Texture2D(src.width, src.height, TextureFormat.RGBA32, true, true) { name = J.Str(td, "name") + "_" + from + "to" + to };
            t.SetPixels32(px);
            t.filterMode = _textures[texIndex] != null ? _textures[texIndex].filterMode : FilterMode.Bilinear;
            t.wrapMode = _textures[texIndex] != null ? _textures[texIndex].wrapMode : TextureWrapMode.Repeat;
            t.Apply(true, false);
            Object.DestroyImmediate(src);
            if (_s.compressTextures) TextureCompression.Compress(t, _ctx.selectedBuildTarget, false, false);
            _ctx.AddObjectToAsset(UniqueId("tex/" + J.Str(td, "file") + "#" + from + to), t);
            _derived[(texIndex, from, to)] = t;
            return t;
        }

        Texture2D WhiteTexture()
        {
            if (_white != null) return _white;
            _white = new Texture2D(4, 4, TextureFormat.RGBA32, false, true) { name = "White" };
            var px = new Color32[16];
            for (int i = 0; i < 16; i++) px[i] = new Color32(255, 255, 255, 255);
            _white.SetPixels32(px);
            _white.Apply(false, false);
            _ctx.AddObjectToAsset(UniqueId("tex/white"), _white);
            return _white;
        }

        Material DefaultMaterial()
        {
            if (_defaultMaterial != null) return _defaultMaterial;
            var pipelineDefault = GraphicsSettings.currentRenderPipeline != null ? GraphicsSettings.currentRenderPipeline.defaultMaterial : null;
            _defaultMaterial = pipelineDefault != null ? pipelineDefault : AssetDatabase.GetBuiltinExtraResource<Material>("Default-Diffuse.mat");
            return _defaultMaterial;
        }

        Material[] MaterialsFor(object indices, int submeshCount)
        {
            var idx = J.Arr(indices);
            var res = new Material[Math.Max(1, submeshCount)];
            for (int i = 0; i < res.Length; i++)
            {
                int mi = i < idx.Count ? (int)J.Num(idx[i], -1) : -1;
                res[i] = mi >= 0 && mi < _materials.Count && _materials[mi] != null ? _materials[mi] : DefaultMaterial();
            }
            return res;
        }

        // ---------------------------------------------------------------- meshes
        void BuildMeshes()
        {
            int index = 0;
            foreach (var mObj in J.Arr(_m, "meshes"))
            {
                var md = J.Obj(mObj);
                Mesh mesh = null;
                try
                {
                    mesh = BuildMesh(md);
                    _ctx.AddObjectToAsset(UniqueId("mesh/" + index + "/" + mesh.name), mesh);
                }
                catch (Exception e)
                {
                    Info.warnings.Add($"Mesh '{J.Str(md, "name")}' failed: {e.Message}");
                    mesh = null;
                }
                _meshes.Add(mesh);
                index++;
            }
        }

        Mesh BuildMesh(Dictionary<string, object> md)
        {
            var mesh = new Mesh { name = J.Str(md, "name", "Mesh") };
            int vcount = J.I(md, "vertexCount");
            mesh.indexFormat = J.I(md, "indexFormat") == 32 ? IndexFormat.UInt32 : IndexFormat.UInt16;
            var streams = J.Obj(md, "streams");

            var pos = Read<Vector3>(J.Get(J.Obj(streams, "position"), "data"));
            if (pos.Length != vcount) throw new InvalidDataException("vertex count mismatch");
            mesh.SetVertices(pos);
            if (J.Has(streams, "normal")) mesh.SetNormals(Read<Vector3>(J.Get(J.Obj(streams, "normal"), "data")));
            bool hasTangents = J.Has(streams, "tangent");
            if (hasTangents) mesh.SetTangents(Read<Vector4>(J.Get(J.Obj(streams, "tangent"), "data")));
            if (_s.importVertexColors && J.Has(streams, "color")) mesh.SetColors(Read<Color>(J.Get(J.Obj(streams, "color"), "data")));
            for (int ch = 0; ch < 8; ch++)
            {
                var s = J.Obj(streams, "uv" + ch);
                if (s == null) continue;
                int comp = J.I(s, "components", 2);
                if (comp == 2) mesh.SetUVs(ch, Read<Vector2>(J.Get(s, "data")));
                else if (comp == 4) mesh.SetUVs(ch, Read<Vector4>(J.Get(s, "data")));
            }

            var subs = J.Arr(md, "submeshes");
            mesh.subMeshCount = Math.Max(1, subs.Count);
            int[] all;
            if (mesh.indexFormat == IndexFormat.UInt32)
                all = Read<int>(J.Get(md, "indices"));
            else
            {
                var u16 = Read<ushort>(J.Get(md, "indices"));
                all = new int[u16.Length];
                for (int i = 0; i < u16.Length; i++) all[i] = u16[i];
            }
            for (int si = 0; si < subs.Count; si++)
            {
                var sd = J.Obj(subs[si]);
                int start = J.I(sd, "start"), count = J.I(sd, "count");
                var tri = new int[count];
                Array.Copy(all, start, tri, 0, count);
                mesh.SetTriangles(tri, si, false);
            }
            mesh.RecalculateBounds();
            if (!hasTangents && J.Has(streams, "uv0")) mesh.RecalculateTangents();
            if (_s.generateLightmapUVs && !J.Has(streams, "uv1"))
            {
                try { Unwrapping.GenerateSecondaryUVSet(mesh); }
                catch (Exception e) { Info.warnings.Add($"Lightmap UVs for '{mesh.name}' failed: {e.Message}"); }
            }
            if (_s.optimizeMeshes) mesh.Optimize();
            if (!_s.readWriteMeshes && _s.colliders == BlendSceneImporter.ColliderMode.None)
            {
                var so = new SerializedObject(mesh);
                var p = so.FindProperty("m_IsReadable");
                if (p != null) { p.boolValue = false; so.ApplyModifiedPropertiesWithoutUndo(); }
            }
            foreach (var a in J.Arr(md, "attributes"))
            {
                var ad = J.Obj(a);
                Info.warnings.Add($"Mesh '{mesh.name}': attribute '{J.Str(ad, "name")}' -> UV{J.I(ad, "channel")} ({J.I(ad, "components")} comp, {J.Str(ad, "domain")})");
            }
            return mesh;
        }

        // ---------------------------------------------------------------- nodes
        void BuildNode(Dictionary<string, object> n, GameObject root)
        {
            var go = new GameObject(J.Str(n, "name", "Object"));
            int parent = J.I(n, "parent", -1);
            var parentGo = parent >= 0 && parent < _nodes.Count ? _nodes[parent] : root;
            go.transform.SetParent(parentGo.transform, false);
            _nodes.Add(go);

            var t = J.Floats(n, "t");
            var r = J.Floats(n, "r");
            var s = J.Floats(n, "s");
            if (t.Length == 3) go.transform.localPosition = new Vector3(t[0], t[1], t[2]);
            if (r.Length == 4) go.transform.localRotation = new Quaternion(r[0], r[1], r[2], r[3]);
            if (s.Length == 3) go.transform.localScale = new Vector3(s[0], s[1], s[2]);
            if (!J.B(n, "active", true)) go.SetActive(false);

            var props = J.Obj(n, "props");
            var stored = props;
            if (props != null && _s.objectInfo == BlendSceneImporter.ObjectInfoMode.CustomProperties)
            {
                // conventions are applied to the GameObject (tag, layer, static…): no need to keep them
                stored = props.Where(kv => !AppliedProps.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
                if (stored.Count == 0) stored = null;
            }
            if (_s.objectInfo == BlendSceneImporter.ObjectInfoMode.All || (_s.objectInfo == BlendSceneImporter.ObjectInfoMode.CustomProperties && stored != null))
            {
                var keep = _s.objectInfo == BlendSceneImporter.ObjectInfoMode.All ? props : stored;
                var info = go.AddComponent<BlendObjectInfo>();
                info.blenderName = J.Str(n, "name");
                info.blenderId = J.Str(n, "id");
                info.blenderType = J.Str(n, "type");
                if (keep != null)
                    foreach (var kv in keep)
                        info.properties.Add(new BlendObjectInfo.Property { key = kv.Key, json = Json.Write(kv.Value) });
            }

            if (J.Has(n, "mesh")) AttachMesh(go, J.I(n, "mesh"), J.Get(n, "materials"));
            if (_s.importLights && J.Has(n, "light")) AttachLight(go, J.I(n, "light"));
            if (_s.importCameras && J.Has(n, "camera")) AttachCamera(go, J.I(n, "camera"), J.B(n, "sceneCamera"));
            if (_s.importSplines && J.Has(n, "splines")) AttachSplines(go, J.Arr(n, "splines"));
            if (_s.importInstances && J.Has(n, "instances")) AttachInstances(go, J.Arr(n, "instances"));

            if (props != null) ApplyConventions(go, props);
        }

        void AttachMesh(GameObject go, int meshIndex, object materialIdx)
        {
            if (meshIndex < 0 || meshIndex >= _meshes.Count || _meshes[meshIndex] == null) return;
            var mesh = _meshes[meshIndex];
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterials = MaterialsFor(materialIdx, mesh.subMeshCount);
            if (_s.markStatic) GameObjectUtility.SetStaticEditorFlags(go, (StaticEditorFlags)~0);
            if (_s.colliders != BlendSceneImporter.ColliderMode.None)
            {
                var mc = go.AddComponent<MeshCollider>();
                mc.sharedMesh = mesh;
                mc.convex = _s.colliders == BlendSceneImporter.ColliderMode.ConvexMesh;
            }
        }

        void AttachLight(GameObject go, int li)
        {
            if (li < 0 || li >= _lights.Count) return;
            LightBuilder.Build(go, _lights[li], _s, _scale);
        }

        void AttachCamera(GameObject go, int ci, bool isSceneCamera)
        {
            var cams = J.Arr(_m, "cameras");
            if (ci < 0 || ci >= cams.Count) return;
            var c = J.Obj(cams[ci]);
            var cam = go.AddComponent<Camera>();
            cam.nearClipPlane = J.F(c, "near", 0.1f) * _scale;
            cam.farClipPlane = J.F(c, "far", 1000f) * _scale;
            if (J.Str(c, "projection") == "ortho")
            {
                cam.orthographic = true;
                cam.orthographicSize = J.F(c, "orthoSize", 5f) * _scale;
            }
            else
            {
                cam.fieldOfView = Mathf.Clamp(J.F(c, "verticalFov", 60f), 0.1f, 179f);
                var sensor = J.Floats(c, "sensor");
                cam.usePhysicalProperties = true;
                cam.focalLength = J.F(c, "focalLength", 50f);
                if (sensor.Length == 2) cam.sensorSize = new Vector2(sensor[0], sensor[1]);
                cam.gateFit = J.Str(c, "gateFit") == "VERTICAL" ? Camera.GateFitMode.Vertical : Camera.GateFitMode.Horizontal;
                var shift = J.Floats(c, "shift");
                if (shift.Length == 2 && sensor.Length == 2)
                {
                    // Blender shift is relative to the larger sensor side, Unity's per axis.
                    float big = Mathf.Max(sensor[0], sensor[1]);
                    cam.lensShift = new Vector2(shift[0] * big / sensor[0], shift[1] * big / sensor[1]);
                }
            }
            cam.enabled = _s.enableCameras;
            if (isSceneCamera && _s.enableCameras) go.tag = "MainCamera";
        }

        void AttachSplines(GameObject go, List<object> splines)
        {
            var data = go.AddComponent<BlendSplineData>();
            foreach (var so in splines)
            {
                var sd = J.Obj(so);
                var sp = new BlendSplineData.Spline
                {
                    closed = J.B(sd, "closed"),
                    points = Read<Vector3>(J.Get(sd, "points")),
                };
                switch (J.Str(sd, "type"))
                {
                    case "bezier": sp.kind = BlendSplineData.Kind.Bezier; break;
                    case "nurbs": sp.kind = BlendSplineData.Kind.Nurbs; break;
                    case "catmull": sp.kind = BlendSplineData.Kind.CatmullRom; break;
                    default: sp.kind = BlendSplineData.Kind.Poly; break;
                }
                if (J.Has(sd, "tangentsIn"))
                {
                    sp.tangentsIn = Read<Vector3>(J.Get(sd, "tangentsIn"));
                    sp.tangentsOut = Read<Vector3>(J.Get(sd, "tangentsOut"));
                }
                data.splines.Add(sp);
                Info.splineCount++;
            }
            var builder = SplineBuilders.Current;
            if (builder != null) builder.Build(go, data);
            else if (!Info.warnings.Contains(SplineBuilders.MissingPackageWarning)) Info.warnings.Add(SplineBuilders.MissingPackageWarning);
        }

        void AttachInstances(GameObject go, List<object> groups)
        {
            foreach (var gObj in groups)
            {
                var g = J.Obj(gObj);
                var flat = Read<float>(J.Get(g, "matrices"));
                int count = flat.Length / 16;
                var mats = new Matrix4x4[count];
                for (int i = 0; i < count; i++)
                {
                    int o = i * 16; // row-major
                    var m = new Matrix4x4();
                    m.SetRow(0, new Vector4(flat[o + 0], flat[o + 1], flat[o + 2], flat[o + 3]));
                    m.SetRow(1, new Vector4(flat[o + 4], flat[o + 5], flat[o + 6], flat[o + 7]));
                    m.SetRow(2, new Vector4(flat[o + 8], flat[o + 9], flat[o + 10], flat[o + 11]));
                    m.SetRow(3, new Vector4(flat[o + 12], flat[o + 13], flat[o + 14], flat[o + 15]));
                    mats[i] = m;
                }
                Info.instanceCount += count;

                if (J.Str(g, "kind") == "light")
                {
                    if (!_s.importLights) continue;
                    int li = J.I(g, "light");
                    for (int i = 0; i < count; i++)
                    {
                        var lgo = new GameObject(_lights[li] != null ? J.Str(_lights[li], "name", "Light") + "_" + i : "Light_" + i);
                        lgo.transform.SetParent(go.transform, false);
                        MatrixUtil.ApplyTo(mats[i], lgo.transform);
                        AttachLight(lgo, li);
                    }
                    continue;
                }

                int mi = J.I(g, "mesh", -1);
                if (mi < 0 || mi >= _meshes.Count || _meshes[mi] == null) continue;
                var mesh = _meshes[mi];
                var materials = MaterialsFor(J.Get(g, "materials"), mesh.subMeshCount);
                bool gpu = _s.instanceMode == BlendSceneImporter.InstanceMode.GPUInstancing ||
                           (_s.instanceMode == BlendSceneImporter.InstanceMode.Auto && count >= Math.Max(1, _s.instancingThreshold));
                if (gpu)
                {
                    var holder = new GameObject(mesh.name + " (x" + count + ")");
                    holder.transform.SetParent(go.transform, false);
                    var ir = holder.AddComponent<BlendInstancedRenderer>();
                    ir.mesh = mesh;
                    ir.materials = materials;
                    ir.localMatrices = mats;
                    ir.shadowCasting = _s.instancesCastShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
                    foreach (var mat in materials)
                        if (mat != null && !mat.enableInstancing && AssetDatabase.GetAssetPath(mat) == "")
                            mat.enableInstancing = true;
                    foreach (var mat in materials)
                        if (mat != null && !mat.enableInstancing)
                            Info.warnings.Add($"Material '{mat.name}' is used for GPU instancing but has 'Enable GPU Instancing' off.");
                }
                else
                {
                    for (int i = 0; i < count; i++)
                    {
                        var igo = new GameObject(mesh.name + "_" + i);
                        igo.transform.SetParent(go.transform, false);
                        MatrixUtil.ApplyTo(mats[i], igo.transform);
                        igo.AddComponent<MeshFilter>().sharedMesh = mesh;
                        igo.AddComponent<MeshRenderer>().sharedMaterials = materials;
                        if (_s.markStatic) GameObjectUtility.SetStaticEditorFlags(igo, (StaticEditorFlags)~0);
                        if (_s.colliders != BlendSceneImporter.ColliderMode.None)
                        {
                            var mc = igo.AddComponent<MeshCollider>();
                            mc.sharedMesh = mesh;
                            mc.convex = _s.colliders == BlendSceneImporter.ColliderMode.ConvexMesh;
                        }
                    }
                }
            }
        }

        static readonly HashSet<string> AppliedProps = new HashSet<string>
            { "unity_tag", "unity_layer", "unity_static", "unity_active", "unity_collider", "unity_id" };

        /// <summary>
        /// Custom property conventions:
        ///   unity_tag (string)  unity_layer (string|int)  unity_static (bool)
        ///   unity_collider ("none"|"mesh"|"convex"|"box")  unity_active (bool)
        /// </summary>
        void ApplyConventions(GameObject go, Dictionary<string, object> props)
        {
            if (props.TryGetValue("unity_tag", out var tag) && tag is string ts && ts.Length > 0)
            {
                if (UnityEditorInternal.InternalEditorUtility.tags.Contains(ts)) go.tag = ts;
                else Info.warnings.Add($"'{go.name}': tag '{ts}' is not defined in the Tag Manager");
            }
            if (props.TryGetValue("unity_layer", out var layer))
            {
                int l = layer is string ls ? LayerMask.NameToLayer(ls) : (int)J.Num(layer, -1);
                if (l >= 0 && l < 32) go.layer = l;
                else Info.warnings.Add($"'{go.name}': layer '{layer}' not found");
            }
            if (props.TryGetValue("unity_static", out var st))
                GameObjectUtility.SetStaticEditorFlags(go, J.Num(st) != 0 ? (StaticEditorFlags)~0 : 0);
            if (props.TryGetValue("unity_active", out var act))
                go.SetActive(J.Num(act) != 0);
            if (props.TryGetValue("unity_collider", out var col) && col is string cs)
            {
                foreach (var c in go.GetComponents<Collider>()) Object.DestroyImmediate(c);
                var mf = go.GetComponent<MeshFilter>();
                switch (cs.ToLowerInvariant())
                {
                    case "mesh":
                    case "convex":
                        if (mf != null)
                        {
                            var mc = go.AddComponent<MeshCollider>();
                            mc.sharedMesh = mf.sharedMesh;
                            mc.convex = cs.ToLowerInvariant() == "convex";
                        }
                        break;
                    case "box":
                        go.AddComponent<BoxCollider>();
                        break;
                }
            }
        }
    }

    /// <summary>Optional Unity Splines integration (see BlendScene.Editor.Splines assembly).</summary>
    public interface ISplineBuilder
    {
        void Build(GameObject go, BlendSplineData data);
    }

    public static class SplineBuilders
    {
        public const string MissingPackageWarning =
            "Curves were imported as BlendSplineData only. Install the 'Splines' package (com.unity.splines 2.x) to also get SplineContainer components.";

        static ISplineBuilder s_Current;
        static bool s_Searched;

        public static ISplineBuilder Current
        {
            get
            {
                if (s_Current == null && !s_Searched)
                {
                    s_Searched = true;
                    var t = TypeCache.GetTypesDerivedFrom<ISplineBuilder>().FirstOrDefault(x => !x.IsAbstract && !x.IsInterface);
                    if (t != null) s_Current = (ISplineBuilder)Activator.CreateInstance(t);
                }
                return s_Current;
            }
            set => s_Current = value;
        }
    }
}
