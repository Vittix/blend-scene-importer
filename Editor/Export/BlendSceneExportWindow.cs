using System.Diagnostics;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace BlendScene.Editor
{
    /// <summary>Tools > Blend Scene > Export to Blender / FBX…</summary>
    public sealed class BlendSceneExportWindow : EditorWindow
    {
        SerializedObject _so;
        Vector2 _scroll;
        BlendSceneExporter.Result _last;

        [SerializeField] BlendSceneExportSettings settings;

        [MenuItem("Tools/Blend Scene/Export to Blender or FBX…", false, 10)]
        public static void Open()
        {
            var w = GetWindow<BlendSceneExportWindow>(true, "Export to Blender / FBX");
            w.minSize = new Vector2(420, 520);
            w.Show();
        }

        [MenuItem("GameObject/Blend Scene/Export Selection to Blender or FBX…", false, 49)]
        static void OpenFromHierarchy()
        {
            Open();
            var w = GetWindow<BlendSceneExportWindow>();
            w.settings.scope = ExportScope.Selection;
        }

        void OnEnable()
        {
            settings = BlendSceneExportSettings.Load();
            _so = new SerializedObject(this);
        }

        void OnDisable() => settings?.Save();

        void P(SerializedProperty root, string name, string label = null)
        {
            var p = root.FindPropertyRelative(name);
            if (p != null) EditorGUILayout.PropertyField(p, label != null ? new GUIContent(label, p.tooltip) : null);
        }

        void OnGUI()
        {
            _so.Update();
            var root = _so.FindProperty("settings");
            _scroll = EditorGUILayout.BeginScrollView(_scroll);

            EditorGUILayout.LabelField("What", EditorStyles.boldLabel);
            P(root, "scope");
            var roots = BlendSceneExporter.GetRoots(settings.scope, out var sceneName);
            EditorGUILayout.HelpBox(roots.Count == 0 ? "Nothing selected." : $"{roots.Count} root object(s): " +
                string.Join(", ", roots.Take(5).Select(r => r.name)) + (roots.Count > 5 ? "…" : ""), roots.Count == 0 ? MessageType.Warning : MessageType.None);
            P(root, "includeInactive");
            P(root, "skipEmptyObjects");
            P(root, "includeLights");
            P(root, "includeCameras");
            P(root, "includeMaterials");
            P(root, "lods", "LODs");
            P(root, "skinnedMeshes");
            P(root, "keepWorldPosition");

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Instancing", EditorStyles.boldLabel);
            P(root, "prefabsAsCollections", "Prefabs → Collection Instances");
            P(root, "gnInstanceThreshold", "GN Instances From");
            EditorGUILayout.HelpBox("Shared meshes always become Blender linked duplicates (one mesh datablock).", MessageType.None);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Output", EditorStyles.boldLabel);
            P(root, "format");
            if (settings.format != ExportFormat.Blend) P(root, "fbxPreset", "FBX Preset");
            P(root, "joinTrianglesToQuads");
            P(root, "packTextures", "Pack Textures In .blend");
            using (new EditorGUILayout.HorizontalScope())
            {
                P(root, "outputPath", "File");
                if (GUILayout.Button("…", GUILayout.Width(28)))
                {
                    string ext = settings.format == ExportFormat.Fbx ? "fbx" : "blend";
                    string dir = string.IsNullOrEmpty(settings.outputPath) ? "" : Path.GetDirectoryName(settings.outputPath);
                    string def = string.IsNullOrEmpty(sceneName) ? "Export" : sceneName;
                    var path = EditorUtility.SaveFilePanel("Export to", dir, def, ext);
                    if (!string.IsNullOrEmpty(path))
                    {
                        root.FindPropertyRelative("outputPath").stringValue = path;
                    }
                }
            }
            P(root, "openInBlender");
            _so.ApplyModifiedProperties();

            EditorGUILayout.Space();
            BlendSceneSettingsProviders.DrawStatus();
            using (new EditorGUI.DisabledScope(roots.Count == 0 || string.IsNullOrEmpty(settings.outputPath) || EditorApplication.isPlaying))
            {
                if (GUILayout.Button("Export", GUILayout.Height(32)))
                {
                    settings.Save();
                    _last = BlendSceneExporter.Export(settings, roots, sceneName);
                    if (_last.ok)
                    {
                        UnityEngine.Debug.Log($"[Blend Scene Export] {_last.blendPath} {_last.fbxPath} {_last.stats}");
                        foreach (var w in _last.warnings) UnityEngine.Debug.LogWarning("[Blend Scene Export] " + w);
                        if (settings.openInBlender && !string.IsNullOrEmpty(_last.blendPath))
                        {
                            var exe = BlenderLocator.Find(out _);
                            if (exe != null) Process.Start(new ProcessStartInfo(exe, "\"" + _last.blendPath + "\"") { UseShellExecute = false });
                        }
                        else
                        {
                            EditorUtility.RevealInFinder(string.IsNullOrEmpty(_last.blendPath) ? _last.fbxPath : _last.blendPath);
                        }
                    }
                    else
                    {
                        UnityEngine.Debug.LogError("[Blend Scene Export] " + _last.error);
                    }
                    GUIUtility.ExitGUI();
                }
            }
            if (EditorApplication.isPlaying) EditorGUILayout.HelpBox("Exit Play mode to export.", MessageType.Info);

            if (_last != null)
            {
                EditorGUILayout.Space();
                if (_last.ok)
                {
                    EditorGUILayout.HelpBox("Done.\n" + string.Join("\n", new[] { _last.blendPath, _last.fbxPath }.Where(x => !string.IsNullOrEmpty(x))) + "\n" + _last.stats, MessageType.Info);
                    foreach (var w in _last.warnings.Take(30)) EditorGUILayout.HelpBox(w, MessageType.Warning);
                }
                else EditorGUILayout.HelpBox(_last.error, MessageType.Error);
            }
            EditorGUILayout.EndScrollView();
        }
    }
}
