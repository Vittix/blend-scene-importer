using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace BlendScene.Editor
{
    [CustomEditor(typeof(BlendSceneImporter))]
    public sealed class BlendSceneImporterEditor : ScriptedImporterEditor
    {
        static readonly string[] Tabs = { "Scene", "Hierarchy", "Geometry Nodes", "Materials", "Report" };
        static int s_Tab;
        static readonly Dictionary<string, bool> s_Foldouts = new Dictionary<string, bool>();

        BlendSceneInfo _info;
        readonly HierarchyFilterView _hierarchy = new HierarchyFilterView();
        Vector2 _reportScroll;

        public override void OnEnable()
        {
            base.OnEnable();
            LoadInfo();
        }

        void LoadInfo()
        {
            var imp = (BlendSceneImporter)target;
            _info = AssetDatabase.LoadAllAssetsAtPath(imp.assetPath).OfType<BlendSceneInfo>().FirstOrDefault();
        }

        protected override void Apply()
        {
            base.Apply();
            EditorApplication.delayCall += LoadInfo;
        }

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            DrawHeaderStatus();
            s_Tab = GUILayout.Toolbar(s_Tab, Tabs);
            EditorGUILayout.Space(4);
            switch (s_Tab)
            {
                case 0: DrawScene(); break;
                case 1: _hierarchy.Draw(serializedObject, _info); break;
                case 2: DrawGeometryNodes(); break;
                case 3: DrawMaterials(); break;
                case 4: DrawReport(); break;
            }
            serializedObject.ApplyModifiedProperties();
            ApplyRevertGUI();
        }

        void DrawHeaderStatus()
        {
            var exe = BlenderLocator.Find(out _);
            if (exe == null)
            {
                EditorGUILayout.HelpBox("Blender not found. Set it in Preferences > Blend Scene Importer.", MessageType.Error);
                if (GUILayout.Button("Open Preferences")) SettingsService.OpenUserPreferences("Preferences/Blend Scene Importer");
            }
            if (_info != null && _info.warnings.Any(w => w.StartsWith("IMPORT FAILED")))
                EditorGUILayout.HelpBox(_info.warnings.First(w => w.StartsWith("IMPORT FAILED")), MessageType.Error);

            using (new EditorGUILayout.HorizontalScope())
            {
                if (_info != null && !string.IsNullOrEmpty(_info.blenderVersion))
                    EditorGUILayout.LabelField($"Blender {_info.blenderVersion} · {_info.importSeconds:0.0}s · pipeline {MaterialFactory.DetectPipeline()}", EditorStyles.miniLabel);
                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(exe == null))
                {
                    if (GUILayout.Button("Open in Blender", EditorStyles.miniButton))
                        Process.Start(new ProcessStartInfo(exe, "\"" + Path.GetFullPath(((AssetImporter)target).assetPath) + "\"") { UseShellExecute = false });
                }
            }
        }

        bool Fold(string key, string label, bool def = true)
        {
            if (!s_Foldouts.TryGetValue(key, out var v)) v = def;
            v = EditorGUILayout.BeginFoldoutHeaderGroup(v, label);
            EditorGUILayout.EndFoldoutHeaderGroup();
            s_Foldouts[key] = v;
            return v;
        }

        void P(string name, string label = null)
        {
            var p = serializedObject.FindProperty(name);
            if (p != null) EditorGUILayout.PropertyField(p, label != null ? new GUIContent(label, p.tooltip) : null, true);
        }

        void DrawScene()
        {
            if (Fold("scene", "Scene"))
            {
                var sceneProp = serializedObject.FindProperty("sceneName");
                if (_info != null && _info.scenes != null && _info.scenes.Length > 1)
                {
                    var opts = new[] { "(active scene)" }.Concat(_info.scenes).ToArray();
                    int cur = string.IsNullOrEmpty(sceneProp.stringValue) ? 0 : System.Array.IndexOf(opts, sceneProp.stringValue);
                    int sel = EditorGUILayout.Popup("Scene", Mathf.Max(0, cur), opts);
                    sceneProp.stringValue = sel <= 0 ? "" : opts[sel];
                }
                else P("sceneName", "Scene");
                P("frame");
                P("useRenderSettings");
                P("importHiddenObjects");
                P("skipRenderDisabled");
                P("allowBlenderScripts");
            }
            if (Fold("geo", "Geometry"))
            {
                P("scaleFactor");
                P("applyUnitScale");
                P("colliders");
                P("generateLightmapUVs");
                P("optimizeMeshes");
                P("readWriteMeshes", "Read/Write");
                P("importVertexColors");
                P("importAttributes", "Named Attributes → UVs");
                P("markStatic");
            }
            if (Fold("inst", "Instances"))
            {
                P("importInstances");
                P("instanceMode");
                if ((BlendSceneImporter.InstanceMode)serializedObject.FindProperty("instanceMode").enumValueIndex == BlendSceneImporter.InstanceMode.Auto)
                    P("instancingThreshold");
                P("instancesCastShadows");
            }
            if (Fold("lights", "Lights & Cameras"))
            {
                P("importLights");
                P("punctualLightScale", "Point/Spot Scale");
                P("sunLightScale", "Sun Scale");
                P("areaLightScale", "Area Scale");
                P("importCameras");
                P("enableCameras");
            }
            if (Fold("splines", "Curves"))
            {
                P("importSplines");
                P("maxSplinesPerObject");
                if (SplineBuilders.Current == null)
                    EditorGUILayout.HelpBox("Install com.unity.splines to get SplineContainer components (BlendSplineData is always created).", MessageType.Info);
            }
        }

        // ------------------------------------------------------------ Geometry Nodes
        void DrawGeometryNodes()
        {
            if (_info == null || _info.gnParams.Count == 0)
            {
                EditorGUILayout.HelpBox("No Geometry Nodes inputs found (exposed inputs of Geometry Nodes modifiers appear here after import).", MessageType.Info);
                return;
            }
            EditorGUILayout.HelpBox("Tick an input to override it. Press Apply: Blender re-evaluates the node tree and the asset is rebuilt. The .blend file is not modified.", MessageType.None);
            var list = serializedObject.FindProperty("gnOverrides");
            foreach (var objGroup in _info.gnParams.GroupBy(p => p.objectName + " ▸ " + p.modifierName))
            {
                if (!Fold("gn:" + objGroup.Key, objGroup.Key)) continue;
                EditorGUI.indentLevel++;
                foreach (var p in objGroup) DrawParam(list, p);
                EditorGUI.indentLevel--;
            }
            EditorGUILayout.Space();
            if (list.arraySize > 0 && GUILayout.Button("Clear all overrides", GUILayout.Width(160)))
                list.ClearArray();
        }

        static int FindOverride(SerializedProperty list, BlendSceneInfo.GNParam p)
        {
            for (int i = 0; i < list.arraySize; i++)
            {
                var e = list.GetArrayElementAtIndex(i);
                if (e.FindPropertyRelative("objectName").stringValue == p.objectName &&
                    e.FindPropertyRelative("modifierName").stringValue == p.modifierName &&
                    e.FindPropertyRelative("identifier").stringValue == p.identifier)
                    return i;
            }
            return -1;
        }

        void DrawParam(SerializedProperty list, BlendSceneInfo.GNParam p)
        {
            int idx = FindOverride(list, p);
            using (new EditorGUILayout.HorizontalScope())
            {
                bool on = EditorGUILayout.Toggle(idx >= 0, GUILayout.Width(28));
                if (on && idx < 0)
                {
                    list.arraySize++;
                    idx = list.arraySize - 1;
                    var e = list.GetArrayElementAtIndex(idx);
                    e.FindPropertyRelative("objectName").stringValue = p.objectName;
                    e.FindPropertyRelative("modifierName").stringValue = p.modifierName;
                    e.FindPropertyRelative("identifier").stringValue = p.identifier;
                    e.FindPropertyRelative("type").stringValue = p.type;
                    e.FindPropertyRelative("floatValue").floatValue = p.floatValue;
                    e.FindPropertyRelative("intValue").intValue = p.intValue;
                    e.FindPropertyRelative("boolValue").boolValue = p.boolValue;
                    e.FindPropertyRelative("vectorValue").vector4Value = p.vectorValue;
                    e.FindPropertyRelative("components").intValue = p.components;
                    e.FindPropertyRelative("stringValue").stringValue = p.stringValue ?? "";
                }
                else if (!on && idx >= 0)
                {
                    list.DeleteArrayElementAtIndex(idx);
                    idx = -1;
                }

                var label = new GUIContent(p.displayName, string.IsNullOrEmpty(p.description) ? p.identifier : p.description);
                if (idx < 0)
                {
                    using (new EditorGUI.DisabledScope(true)) DrawValue(label, p, null);
                }
                else
                {
                    DrawValue(label, p, list.GetArrayElementAtIndex(idx));
                }
            }
        }

        static void DrawValue(GUIContent label, BlendSceneInfo.GNParam p, SerializedProperty e)
        {
            switch (p.type)
            {
                case "float":
                {
                    float v = e != null ? e.FindPropertyRelative("floatValue").floatValue : p.floatValue;
                    v = p.hasRange && p.max - p.min < 1e5f ? EditorGUILayout.Slider(label, v, p.min, p.max) : EditorGUILayout.FloatField(label, v);
                    if (e != null) e.FindPropertyRelative("floatValue").floatValue = v;
                    break;
                }
                case "int":
                {
                    int v = e != null ? e.FindPropertyRelative("intValue").intValue : p.intValue;
                    v = p.hasRange && p.max - p.min < 1e6f ? EditorGUILayout.IntSlider(label, v, (int)p.min, (int)p.max) : EditorGUILayout.IntField(label, v);
                    if (e != null) e.FindPropertyRelative("intValue").intValue = v;
                    break;
                }
                case "bool":
                {
                    bool v = e != null ? e.FindPropertyRelative("boolValue").boolValue : p.boolValue;
                    v = EditorGUILayout.Toggle(label, v);
                    if (e != null) e.FindPropertyRelative("boolValue").boolValue = v;
                    break;
                }
                case "color":
                {
                    var vec = e != null ? e.FindPropertyRelative("vectorValue").vector4Value : p.vectorValue;
                    // Blender colors are linear; show them as gamma in the picker
                    var col = new Color(vec.x, vec.y, vec.z, vec.w).gamma;
                    col = EditorGUILayout.ColorField(label, col, true, true, true);
                    var lin = col.linear;
                    if (e != null) e.FindPropertyRelative("vectorValue").vector4Value = new Vector4(lin.r, lin.g, lin.b, col.a);
                    break;
                }
                case "vector":
                {
                    var vec = e != null ? e.FindPropertyRelative("vectorValue").vector4Value : p.vectorValue;
                    if (p.components == 2) vec = EditorGUILayout.Vector2Field(label, vec);
                    else if (p.components == 4) vec = EditorGUILayout.Vector4Field(label, vec);
                    else vec = EditorGUILayout.Vector3Field(label, vec);
                    if (e != null) e.FindPropertyRelative("vectorValue").vector4Value = vec;
                    break;
                }
                case "enum":
                {
                    string v = e != null ? e.FindPropertyRelative("stringValue").stringValue : p.stringValue;
                    int cur = System.Array.IndexOf(p.options, v);
                    var names = p.options.Select((o, i) => i < p.optionNames.Length && !string.IsNullOrEmpty(p.optionNames[i]) ? p.optionNames[i] : o).ToArray();
                    int sel = EditorGUILayout.Popup(label.text, Mathf.Max(0, cur), names);
                    if (e != null && sel >= 0 && sel < p.options.Length) e.FindPropertyRelative("stringValue").stringValue = p.options[sel];
                    break;
                }
                default:
                {
                    string v = e != null ? e.FindPropertyRelative("stringValue").stringValue : p.stringValue;
                    v = EditorGUILayout.TextField(label, v);
                    if (e != null) e.FindPropertyRelative("stringValue").stringValue = v;
                    break;
                }
            }
        }

        // ------------------------------------------------------------ Materials
        string _searchFolder;
        bool _overwriteRemaps = true;

        void DrawMaterials()
        {
            P("importMaterials");
            var msProp = serializedObject.FindProperty("materialShader");
            var names = new[] { "(Project default: " + BlendSceneProjectSettings.instance.defaultImportShader + ")" }.Concat(ShaderProfiles.Names()).ToArray();
            int curShader = string.IsNullOrEmpty(msProp.stringValue) ? 0 : Mathf.Max(0, System.Array.IndexOf(names, msProp.stringValue));
            int selShader = EditorGUILayout.Popup("Shader", curShader, names);
            msProp.stringValue = selShader <= 0 ? "" : names[selShader];
            P("vertexColorShader");
            P("vertexColorsLinear");
            P("maxTextureSize");
            P("compressTextures");
            EditorGUILayout.Space();
            var imp = (BlendSceneImporter)target;
            if (_info == null || _info.materialNames.Count == 0)
            {
                EditorGUILayout.HelpBox("Import once to list materials.", MessageType.Info);
                return;
            }
            EditorGUILayout.LabelField("Remap Blender materials to project materials", EditorStyles.boldLabel);
            var map = imp.GetExternalObjectMap();
            bool changed = false;
            foreach (var name in _info.materialNames.Distinct())
            {
                var id = new AssetImporter.SourceAssetIdentifier(typeof(Material), name);
                map.TryGetValue(id, out var cur);
                var next = EditorGUILayout.ObjectField(name, cur, typeof(Material), false) as Material;
                if (next != cur)
                {
                    if (next != null) imp.AddRemap(id, next);
                    else imp.RemoveRemap(id);
                    changed = true;
                }
            }
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Use existing project materials (matched by name)", EditorStyles.boldLabel);
            if (_searchFolder == null) _searchFolder = imp.materialSearchFolder ?? "";
            using (new EditorGUILayout.HorizontalScope())
            {
                var folderAsset = string.IsNullOrEmpty(_searchFolder) ? null : AssetDatabase.LoadAssetAtPath<DefaultAsset>(_searchFolder);
                var pick = EditorGUILayout.ObjectField(new GUIContent("Search Folder", "Searched recursively. Empty = whole project."), folderAsset, typeof(DefaultAsset), false) as DefaultAsset;
                if (pick != folderAsset)
                {
                    var path = pick == null ? "" : AssetDatabase.GetAssetPath(pick);
                    if (pick == null || AssetDatabase.IsValidFolder(path)) _searchFolder = path;
                }
                if (GUILayout.Button("…", GUILayout.Width(24)))
                {
                    var abs = EditorUtility.OpenFolderPanel("Materials folder", string.IsNullOrEmpty(_searchFolder) ? "Assets" : _searchFolder, "");
                    var rel = MaterialRemapper.ToProjectPath(abs);
                    if (rel != null) _searchFolder = rel;
                    else if (!string.IsNullOrEmpty(abs)) EditorUtility.DisplayDialog("Search and Remap", "Choose a folder inside the project.", "OK");
                }
            }
            _overwriteRemaps = EditorGUILayout.Toggle(new GUIContent("Replace Existing Remaps", "Off: only empty slots are filled."), _overwriteRemaps);
            if (GUILayout.Button(new GUIContent("Search and Remap",
                    "Finds .mat assets named like the Blender materials (also without Blender's .001 suffix) and uses them instead of the generated ones.")))
            {
                imp.materialSearchFolder = _searchFolder;
                var r = MaterialRemapper.SearchAndRemap(imp, _info.materialNames, _info.materialAssetGuids, _searchFolder, _overwriteRemaps);
                UnityEngine.Debug.Log("[Blend Scene Importer] Search and Remap on " + imp.assetPath + "\n" + r.Summary(1000));
                EditorUtility.DisplayDialog("Search and Remap", r.Summary(), "OK");
                changed = true;
            }
            EditorGUILayout.Space();
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Extract Materials…", GUILayout.Width(150))) changed |= ExtractMaterials(imp);
                if (GUILayout.Button("Clear Remaps", GUILayout.Width(110)))
                {
                    foreach (var name in _info.materialNames) imp.RemoveRemap(new AssetImporter.SourceAssetIdentifier(typeof(Material), name));
                    changed = true;
                }
            }
            if (changed)
            {
                EditorUtility.SetDirty(imp);
                imp.SaveAndReimport();
                GUIUtility.ExitGUI();
            }
        }

        static bool ExtractMaterials(BlendSceneImporter imp)
        {
            var folder = EditorUtility.SaveFolderPanel("Extract materials to", Path.GetDirectoryName(imp.assetPath), "Materials");
            if (string.IsNullOrEmpty(folder)) return false;
            var root = Path.GetFullPath(".").Replace('\\', '/') + "/";
            folder = folder.Replace('\\', '/');
            if (!folder.StartsWith(root)) { EditorUtility.DisplayDialog("Extract Materials", "Choose a folder inside the project.", "OK"); return false; }
            var rel = folder.Substring(root.Length);
            var mats = AssetDatabase.LoadAllAssetsAtPath(imp.assetPath).OfType<Material>().ToList();
            AssetDatabase.StartAssetEditing();
            try
            {
                foreach (var m in mats)
                {
                    var path = AssetDatabase.GenerateUniqueAssetPath($"{rel}/{m.name}.mat");
                    var err = AssetDatabase.ExtractAsset(m, path);
                    if (!string.IsNullOrEmpty(err)) UnityEngine.Debug.LogWarning("[Blend Scene Importer] " + err);
                }
            }
            finally { AssetDatabase.StopAssetEditing(); }
            return true;
        }

        // ------------------------------------------------------------ Report
        void DrawReport()
        {
            if (_info == null) { EditorGUILayout.HelpBox("No report yet.", MessageType.Info); return; }
            EditorGUILayout.LabelField("Source", _info.sourceFile);
            EditorGUILayout.LabelField("Scene / frame", $"{_info.sceneName} / {_info.frame}");
            EditorGUILayout.LabelField("Exporter", _info.exporterVersion);
            EditorGUILayout.LabelField("Objects", _info.nodeCount.ToString() +
                (_info.excludedCount + _info.emptySkippedCount > 0 ? $"  ({_info.excludedCount} excluded, {_info.emptySkippedCount} empty skipped)" : ""));
            EditorGUILayout.LabelField("Meshes / Materials / Textures", $"{_info.meshCount} / {_info.materialCount} / {_info.textureCount}");
            EditorGUILayout.LabelField("Lights / Cameras", $"{_info.lightCount} / {_info.cameraCount}");
            EditorGUILayout.LabelField("Instances / Splines", $"{_info.instanceCount} / {_info.splineCount}");
            EditorGUILayout.Space();
            EditorGUILayout.LabelField($"Notes & warnings ({_info.warnings.Count})", EditorStyles.boldLabel);
            _reportScroll = EditorGUILayout.BeginScrollView(_reportScroll, GUILayout.MaxHeight(300));
            foreach (var w in _info.warnings) EditorGUILayout.HelpBox(w, w.Contains("->") ? MessageType.None : MessageType.Warning);
            EditorGUILayout.EndScrollView();
            if (BlendSceneProjectSettings.instance.keepTempFiles)
            {
                var guid = AssetDatabase.AssetPathToGUID(((AssetImporter)target).assetPath);
                var dir = Path.Combine(Path.GetFullPath("Library"), "BlendSceneImporter", guid);
                if (Directory.Exists(dir) && GUILayout.Button("Show exporter output", GUILayout.Width(170))) EditorUtility.RevealInFinder(dir);
            }
        }
    }
}
