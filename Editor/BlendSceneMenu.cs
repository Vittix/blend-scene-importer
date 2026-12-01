using System.Linq;
using UnityEditor;
using UnityEngine;

namespace BlendScene.Editor
{
    static class BlendSceneMenu
    {
        const string Root = "Assets/Blend Scene Importer/";

        static string[] SelectedBlends() => Selection.assetGUIDs.Select(AssetDatabase.GUIDToAssetPath)
            .Where(p => p.EndsWith(".blend", System.StringComparison.OrdinalIgnoreCase)).ToArray();

        [MenuItem(Root + "Use Blend Scene Importer", false, 30)]
        static void UseSelected()
        {
            foreach (var p in SelectedBlends()) AssetDatabase.SetImporterOverride<BlendSceneImporter>(p);
        }

        [MenuItem(Root + "Use Blend Scene Importer", true)]
        static bool UseSelectedValidate() => SelectedBlends().Length > 0;

        [MenuItem(Root + "Use Unity Default Importer", false, 31)]
        static void DefaultSelected()
        {
            foreach (var p in SelectedBlends()) AssetDatabase.ClearImporterOverride(p);
        }

        [MenuItem(Root + "Use Unity Default Importer", true)]
        static bool DefaultSelectedValidate() => SelectedBlends().Length > 0;

        [MenuItem(Root + "Reimport", false, 32)]
        static void ReimportSelected()
        {
            foreach (var p in SelectedBlends()) AssetDatabase.ImportAsset(p, ImportAssetOptions.ForceUpdate);
        }

        [MenuItem(Root + "Reimport", true)]
        static bool ReimportSelectedValidate() => SelectedBlends().Length > 0;

        public static void UseForAll()
        {
            var paths = AssetDatabase.FindAssets("", new[] { "Assets" }).Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.EndsWith(".blend", System.StringComparison.OrdinalIgnoreCase)).Distinct().ToArray();
            foreach (var p in paths)
                if (AssetDatabase.GetImporterOverride(p) != typeof(BlendSceneImporter))
                    AssetDatabase.SetImporterOverride<BlendSceneImporter>(p);
            Debug.Log($"[Blend Scene Importer] {paths.Length} .blend file(s) use the Blend Scene Importer.");
        }
    }

    /// <summary>Switches new .blend files to this importer when enabled in Project Settings.</summary>
    sealed class BlendSceneAutoAssign : AssetPostprocessor
    {
        static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
        {
            if (!BlendSceneProjectSettings.instance.autoUseForBlendFiles) return;
            var todo = imported.Where(p => p.EndsWith(".blend", System.StringComparison.OrdinalIgnoreCase)
                                           && p.StartsWith("Assets/")
                                           && AssetDatabase.GetImporterOverride(p) == null).ToArray();
            if (todo.Length == 0) return;
            EditorApplication.delayCall += () =>
            {
                foreach (var p in todo)
                    if (AssetDatabase.GetImporterOverride(p) == null)
                        AssetDatabase.SetImporterOverride<BlendSceneImporter>(p);
            };
        }
    }

    /// <summary>Reimports .blend assets when the Blender executable or version changes on this machine.</summary>
    [InitializeOnLoad]
    static class BlenderDependency
    {
        public const string Key = "BlendSceneImporter/Blender";

        static BlenderDependency()
        {
            EditorApplication.delayCall += Register;
        }

        public static void Register()
        {
            var exe = BlenderLocator.Find(out _);
            string stamp = exe == null ? "none" : exe + "|" + System.IO.File.GetLastWriteTimeUtc(exe).Ticks;
            var hash = Hash128.Compute(stamp);
            AssetDatabase.RegisterCustomDependency(Key, hash);
        }
    }
}
