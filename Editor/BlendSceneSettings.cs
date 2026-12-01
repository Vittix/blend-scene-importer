using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace BlendScene.Editor
{
    /// <summary>Project-wide settings (shared through version control).</summary>
    [FilePath("ProjectSettings/BlendSceneImporterSettings.asset", FilePathAttribute.Location.ProjectFolder)]
    public sealed class BlendSceneProjectSettings : ScriptableSingleton<BlendSceneProjectSettings>
    {
        [Tooltip("Automatically use the Blend Scene Importer for every .blend file added to the project.")]
        public bool autoUseForBlendFiles = true;

        [Tooltip("Optional Blender executable, absolute or relative to the project folder (e.g. Tools/Blender/blender.exe). The per-user path in Preferences wins.")]
        public string blenderPath = "";

        [Tooltip("Maximum time for one Blender export, in seconds.")]
        public int timeoutSeconds = 600;

        [Tooltip("Keep the Blender output (manifest, buffers, textures, log) in Library/BlendSceneImporter for debugging.")]
        public bool keepTempFiles = false;

        [Tooltip("Custom shaders the importer can create and the exporter can read (e.g. your Shader Graphs).")]
        public List<ShaderProfile> shaderProfiles = ShaderProfile.DefaultPresets();

        [Tooltip("Shader used for materials of imported .blend files unless the importer or the Blender material (custom property 'unity_shader') says otherwise.")]
        public string defaultImportShader = ShaderProfiles.PipelineLit;

        public void SaveSettings() => Save(true);
    }

    static class BlendSceneSettingsProviders
    {
        static SerializedObject s_ProfilesSO;

        [SettingsProvider]
        static SettingsProvider UserPrefs() => new SettingsProvider("Preferences/Blend Scene Importer", SettingsScope.User)
        {
            keywords = new[] { "blender", "blend", "importer" },
            guiHandler = _ => DrawUser(),
        };

        [SettingsProvider]
        static SettingsProvider Project() => new SettingsProvider("Project/Blend Scene Importer", SettingsScope.Project)
        {
            keywords = new[] { "blender", "blend", "importer" },
            guiHandler = _ => DrawProject(),
        };

        static void DrawUser()
        {
            EditorGUILayout.LabelField("Blender executable (this machine)", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                var p = EditorGUILayout.DelayedTextField(BlenderLocator.UserPath);
                if (p != BlenderLocator.UserPath) SetUserPath(p);
                if (GUILayout.Button("Browse", GUILayout.Width(70)))
                {
                    string ext = Application.platform == RuntimePlatform.WindowsEditor ? "exe" : "";
                    string dir = string.IsNullOrEmpty(p) ? "" : Path.GetDirectoryName(p);
                    var sel = EditorUtility.OpenFilePanel("Blender executable", dir, ext);
                    if (!string.IsNullOrEmpty(sel)) SetUserPath(sel);
                }
            }
            DrawStatus();
            EditorGUILayout.Space();
            if (GUILayout.Button("Auto-detect", GUILayout.Width(120)))
            {
                var list = BlenderLocator.AutoDetect();
                if (list.Count > 0) SetUserPath(list[0]);
                else EditorUtility.DisplayDialog("Blend Scene Importer", "No Blender installation found in the standard locations.", "OK");
            }
        }

        static void SetUserPath(string p)
        {
            BlenderLocator.UserPath = p;
            BlenderDependency.Register();
            AssetDatabase.Refresh(); // .blend assets depending on the Blender executable reimport
        }

        internal static void DrawStatus()
        {
            var exe = BlenderLocator.Find(out var src);
            if (exe == null)
                EditorGUILayout.HelpBox("Blender not found. Set the path above (Blender 4.3+, 5.3 recommended).", MessageType.Error);
            else
                EditorGUILayout.HelpBox($"Using ({src}): {exe}\n{BlenderLocator.GetVersion(exe)}", MessageType.Info);
        }

        static void DrawProject()
        {
            var s = BlendSceneProjectSettings.instance;
            EditorGUI.BeginChangeCheck();
            s.autoUseForBlendFiles = EditorGUILayout.Toggle(new GUIContent("Use for all .blend files", "New .blend files use the Blend Scene Importer instead of Unity's FBX-based one."), s.autoUseForBlendFiles);
            s.blenderPath = EditorGUILayout.TextField(new GUIContent("Blender path (project)", "Absolute or relative to the project folder. Per-user Preferences override it."), s.blenderPath);
            s.timeoutSeconds = Mathf.Max(10, EditorGUILayout.IntField("Timeout (s)", s.timeoutSeconds));
            s.keepTempFiles = EditorGUILayout.Toggle("Keep temp files", s.keepTempFiles);
            if (EditorGUI.EndChangeCheck())
            {
                s.SaveSettings();
                BlenderDependency.Register();
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Materials / custom shaders", EditorStyles.boldLabel);
            var names = ShaderProfiles.Names();
            int cur = Mathf.Max(0, System.Array.IndexOf(names, s.defaultImportShader));
            int sel = EditorGUILayout.Popup(new GUIContent("Default import shader", "Shader for materials of imported .blend files (per-file override in the importer, per-material with the Blender custom property 'unity_shader')."), cur, names.Select(n => new GUIContent(n)).ToArray());
            if (sel != cur) { s.defaultImportShader = names[sel]; s.SaveSettings(); }

            s_ProfilesSO ??= new SerializedObject(s);
            s_ProfilesSO.Update();
            EditorGUILayout.PropertyField(s_ProfilesSO.FindProperty("shaderProfiles"), new GUIContent("Shader profiles"), true);
            if (s_ProfilesSO.ApplyModifiedPropertiesWithoutUndo()) s.SaveSettings();
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Add Retro presets", GUILayout.Width(150)))
                {
                    foreach (var p in ShaderProfile.DefaultPresets())
                        if (s.shaderProfiles.All(x => x == null || x.shaderName != p.shaderName)) s.shaderProfiles.Add(p);
                    s.SaveSettings();
                }
                if (GUILayout.Button("Check shaders", GUILayout.Width(120)))
                {
                    foreach (var p in s.shaderProfiles.Where(x => x != null))
                        Debug.Log($"[Blend Scene Importer] {p.DisplayName}: " + (p.Resolve() != null ? "found" : "NOT FOUND in this project"));
                }
            }
            EditorGUILayout.HelpBox("Each profile maps a shader's properties to Blender's Principled BSDF. Import: materials are created with the chosen shader. " +
                "Export: materials using a profiled shader are read through the profile; their other float/vector/color properties become Blender material custom properties with the same name and come back on re-import.", MessageType.None);
            EditorGUILayout.Space();
            DrawStatus();
            EditorGUILayout.Space();
            if (GUILayout.Button("Switch all .blend files to Blend Scene Importer", GUILayout.Width(320)))
                BlendSceneMenu.UseForAll();
        }
    }
}
