using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.IO;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace BlendScene.Editor
{
    /// <summary>
    /// Imports .blend files by evaluating them in Blender (headless) and rebuilding the scene in Unity:
    /// meshes with modifiers and Geometry Nodes applied, instances, lights, cameras, splines, materials.
    /// It is registered as an alternative importer for .blend (select it in the asset's Importer dropdown,
    /// or enable "Use for all .blend files" in Project Settings).
    /// </summary>
    [ScriptedImporter(Version, null, new[] { "blend" }, ImportQueueOffset)]
    [HelpURL("https://docs.blender.org/api/current/")]
    public sealed class BlendSceneImporter : ScriptedImporter
    {
        public const int Version = 5;
        const int ImportQueueOffset = 100; // after textures/materials that may be used for remapping

        public enum InstanceMode { Auto, GameObjects, GPUInstancing }
        public enum ColliderMode { None, Mesh, ConvexMesh }

        [Serializable]
        public class GNOverride
        {
            public string objectName;
            public string modifierName;
            public string identifier;
            public string type;
            public float floatValue;
            public int intValue;
            public bool boolValue;
            public Vector4 vectorValue;
            public int components = 3;
            public string stringValue = "";
        }

        // Scene
        [Tooltip("Blender scene to import (empty = the file's active scene).")]
        public string sceneName = "";
        [Tooltip("Frame to evaluate (-1 = the frame saved in the file).")]
        public int frame = -1;
        [Tooltip("Evaluate modifiers with their Render visibility and levels instead of Viewport ones.")]
        public bool useRenderSettings = false;
        [Tooltip("Import objects hidden in the viewport (they are created inactive).")]
        public bool importHiddenObjects = true;
        [Tooltip("Skip objects disabled for rendering (camera icon) in Blender.")]
        public bool skipRenderDisabled = true;
        [Tooltip("Allow Python drivers / scripts stored in the .blend to run during evaluation.")]
        public bool allowBlenderScripts = false;

        // Geometry
        public float scaleFactor = 1f;
        [Tooltip("Apply Blender's Unit Scale (Scene > Units).")]
        public bool applyUnitScale = true;
        public ColliderMode colliders = ColliderMode.None;
        public bool generateLightmapUVs = false;
        public bool optimizeMeshes = true;
        public bool readWriteMeshes = false;
        public bool importVertexColors = true;
        [Tooltip("Export named attributes (e.g. from Geometry Nodes) into free UV channels.")]
        public bool importAttributes = true;
        [Tooltip("Mark imported renderers as static (lightmapping, batching, occlusion, navigation).")]
        public bool markStatic = false;

        // Instances
        public bool importInstances = true;
        public InstanceMode instanceMode = InstanceMode.Auto;
        [Tooltip("In Auto mode, groups with at least this many copies are drawn with GPU instancing.")]
        public int instancingThreshold = 64;
        public bool instancesCastShadows = true;

        // Materials
        public bool importMaterials = true;
        [Tooltip("Shader for this file's materials: empty = Project Settings default. Blender materials can override it with the custom property 'unity_shader'.")]
        public string materialShader = "";
        [Tooltip("Project folder searched by 'Search and Remap' for materials with the same name as the Blender ones. Empty = whole project.")]
        public string materialSearchFolder = "";
        [Tooltip("Materials whose Base Color is multiplied by a Color Attribute use the bundled 'BlendScene/Lit Vertex Color' shader (URP / Built-in).")]
        public bool vertexColorShader = true;
        [Tooltip("Vertex colors in linear space (matches Blender shading) or sRGB (convention of many Unity shaders).")]
        public bool vertexColorsLinear = true;
        public int maxTextureSize = 4096;
        public bool compressTextures = true;

        // Lights & cameras
        public bool importLights = true;
        [Tooltip("Multiplier on the physically converted intensities (Point & Spot).")]
        public float punctualLightScale = 1f;
        public float sunLightScale = 1f;
        public float areaLightScale = 1f;
        public bool importCameras = true;
        [Tooltip("Cameras are created disabled so they do not take over rendering. Enable to keep them active.")]
        public bool enableCameras = false;

        // Splines
        public bool importSplines = true;
        public int maxSplinesPerObject = 2000;

        // Hierarchy filter
        [Tooltip("Blender objects (name) left out of the import, together with everything parented under them.")]
        public List<string> excludedObjects = new List<string>();
        [Tooltip("Wildcard patterns on Blender object names (* and ?, case-insensitive), e.g. Unity-RecorderSessions*. Matching objects and their children are left out.")]
        public List<string> excludePatterns = new List<string>();
        [Tooltip("Leave out empties (and armatures) with nothing imported below them. Empties with custom properties are kept.")]
        public bool skipEmptyObjects = false;

        public enum ObjectInfoMode
        {
            [Tooltip("No BlendObjectInfo components. Custom properties are not available to postprocessors.")]
            None,
            [Tooltip("Only on objects with custom properties that are not already applied (unity_tag, unity_layer, unity_static… are applied and not stored).")]
            CustomProperties,
            [Tooltip("On every object, with all custom properties.")]
            All,
        }
        [Tooltip("BlendObjectInfo keeps the Blender name and custom properties on the imported objects (used by postprocessors and scripts).")]
        public ObjectInfoMode objectInfo = ObjectInfoMode.CustomProperties;

        public List<GNOverride> gnOverrides = new List<GNOverride>();

        public override void OnImportAsset(AssetImportContext ctx)
        {
            var sw = Stopwatch.StartNew();
            ctx.DependsOnCustomDependency(BlenderDependency.Key);
            var exe = BlenderLocator.Find(out _);
            if (exe == null)
            {
                Fail(ctx, "Blender executable not found. Set it in Preferences > Blend Scene Importer (Blender 4.3+, 5.3 recommended).");
                return;
            }

            var ps = BlendSceneProjectSettings.instance;
            string guid = AssetDatabase.AssetPathToGUID(ctx.assetPath);
            string work = Path.Combine(Path.GetFullPath("Library"), "BlendSceneImporter", string.IsNullOrEmpty(guid) ? Path.GetFileNameWithoutExtension(ctx.assetPath) : guid);
            try
            {
                if (Directory.Exists(work)) Directory.Delete(work, true);
            }
            catch (Exception e)
            {
                ctx.LogImportWarning("Could not clean temp folder: " + e.Message);
            }

            var options = new Dictionary<string, object>
            {
                { "scene", sceneName ?? "" },
                { "frame", frame >= 0 ? (object)frame : null },
                { "useRenderSettings", useRenderSettings },
                { "skipRenderHidden", skipRenderDisabled },
                { "exportHidden", importHiddenObjects },
                { "maxTextureSize", importMaterials ? maxTextureSize : 1 },
                { "maxSplines", maxSplinesPerObject },
                { "exportTangents", true },
                { "vertexColorsSrgb", !vertexColorsLinear },
                { "exportAttributes", importAttributes },
                { "exclude", excludedObjects.Where(x => !string.IsNullOrEmpty(x)).Cast<object>().ToList() },
                { "excludePatterns", excludePatterns.Where(x => !string.IsNullOrWhiteSpace(x)).Cast<object>().ToList() },
                { "skipEmpty", skipEmptyObjects },
            };
            var overrides = new List<object>();
            foreach (var o in gnOverrides) overrides.Add(OverrideToJson(o));

            var res = BlenderRunner.Export(exe, Path.GetFullPath(ctx.assetPath), work, Json.Write(options), Json.Write(overrides),
                allowBlenderScripts, ps.timeoutSeconds);
            if (!res.ok)
            {
                Fail(ctx, res.error);
                Cleanup(work, ps);
                return;
            }

            try
            {
                var manifest = J.Obj(Json.Parse(File.ReadAllText(Path.Combine(work, "manifest.json"))));
                var bin = File.ReadAllBytes(Path.Combine(work, "data.bin"));
                var builder = new SceneBuilder(ctx, this, manifest, bin, work);
                var root = builder.Build();
                builder.Info.importSeconds = (float)sw.Elapsed.TotalSeconds;
                foreach (var w in builder.Info.warnings) ctx.LogImportWarning(w);
                BlendScenePostprocessors.Run(ctx, root, manifest, this);

                foreach (var dep in J.Arr(manifest, "dependencies"))
                {
                    var rel = ToProjectRelative(dep as string);
                    if (rel != null) ctx.DependsOnSourceAsset(rel);
                }
            }
            catch (Exception e)
            {
                Fail(ctx, "Building the Unity scene failed: " + e);
            }
            Cleanup(work, ps);
        }

        static object OverrideToJson(GNOverride o)
        {
            object v;
            switch (o.type)
            {
                case "float": v = o.floatValue; break;
                case "int": v = o.intValue; break;
                case "bool": v = o.boolValue; break;
                case "string":
                case "enum": v = o.stringValue ?? ""; break;
                case "vector":
                case "color":
                {
                    int n = Mathf.Clamp(o.components, 1, 4);
                    var l = new List<object>();
                    for (int i = 0; i < n; i++) l.Add(o.vectorValue[i]);
                    v = l;
                    break;
                }
                default: v = o.floatValue; break;
            }
            return new Dictionary<string, object>
            {
                { "object", o.objectName }, { "modifier", o.modifierName }, { "identifier", o.identifier }, { "value", v },
            };
        }

        static string ToProjectRelative(string abs)
        {
            if (string.IsNullOrEmpty(abs)) return null;
            var root = Path.GetFullPath(Path.Combine(Application.dataPath, "..")).Replace('\\', '/').TrimEnd('/') + "/";
            var p = Path.GetFullPath(abs).Replace('\\', '/');
            if (!p.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            var rel = p.Substring(root.Length);
            return rel.StartsWith("Assets/") || rel.StartsWith("Packages/") ? rel : null;
        }

        static void Cleanup(string work, BlendSceneProjectSettings ps)
        {
            if (ps.keepTempFiles) return;
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { /* ignore */ }
        }

        static void Fail(AssetImportContext ctx, string msg)
        {
            ctx.LogImportError("[Blend Scene Importer] " + ctx.assetPath + ": " + msg);
            var root = new GameObject(Path.GetFileNameWithoutExtension(ctx.assetPath));
            ctx.AddObjectToAsset("root", root);
            ctx.SetMainObject(root);
            var info = ScriptableObject.CreateInstance<BlendSceneInfo>();
            info.name = "Import Report";
            info.warnings.Add("IMPORT FAILED: " + msg);
            ctx.AddObjectToAsset("info", info);
        }
    }
}
