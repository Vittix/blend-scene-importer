using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace BlendScene.Editor
{
    /// <summary>
    /// Implement this in any Editor assembly to customise imported .blend scenes
    /// (add components, set layers, replace objects with prefabs ...).
    /// Classes are discovered automatically; no registration needed.
    /// </summary>
    public interface IBlendScenePostprocessor
    {
        /// <summary>Lower runs first.</summary>
        int Order { get; }

        void OnPostprocess(BlendSceneImportArgs args);
    }

    public sealed class BlendSceneImportArgs
    {
        public AssetImportContext Context;
        public GameObject Root;
        public BlendSceneImporter Importer;
        /// <summary>Raw exporter manifest (see Documentation~/FORMAT.md).</summary>
        public Dictionary<string, object> Manifest;

        /// <summary>All imported objects with a given Blender custom property.</summary>
        public IEnumerable<(GameObject go, BlendObjectInfo info)> WithProperty(string key) =>
            Root.GetComponentsInChildren<BlendObjectInfo>(true).Where(i => i.TryGetJson(key, out _)).Select(i => (i.gameObject, i));
    }

    static class BlendScenePostprocessors
    {
        static List<IBlendScenePostprocessor> s_List;

        public static void Run(AssetImportContext ctx, GameObject root, Dictionary<string, object> manifest, BlendSceneImporter importer)
        {
            if (s_List == null)
            {
                s_List = new List<IBlendScenePostprocessor>();
                foreach (var t in TypeCache.GetTypesDerivedFrom<IBlendScenePostprocessor>())
                {
                    if (t.IsAbstract || t.IsInterface || t.GetConstructor(Type.EmptyTypes) == null) continue;
                    try { s_List.Add((IBlendScenePostprocessor)Activator.CreateInstance(t)); }
                    catch (Exception e) { Debug.LogException(e); }
                }
                s_List.Sort((a, b) => a.Order.CompareTo(b.Order));
            }
            var args = new BlendSceneImportArgs { Context = ctx, Root = root, Importer = importer, Manifest = manifest };
            foreach (var p in s_List)
            {
                try { p.OnPostprocess(args); }
                catch (Exception e) { ctx.LogImportError($"Postprocessor {p.GetType().Name} failed: {e}"); }
            }
        }
    }
}
