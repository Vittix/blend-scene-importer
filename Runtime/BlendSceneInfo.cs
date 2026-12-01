using System;
using System.Collections.Generic;
using UnityEngine;

namespace BlendScene
{
    /// <summary>Import report stored inside each imported .blend (read by the importer inspector).</summary>
    public sealed class BlendSceneInfo : ScriptableObject
    {
        [Serializable]
        public class GNParam
        {
            public string objectName;
            public string modifierName;
            public string identifier;
            public string displayName;
            public string description;
            public string type;          // float int bool vector color string enum
            public Vector4 vectorValue;
            public int components;
            public float floatValue;
            public int intValue;
            public bool boolValue;
            public string stringValue;
            public bool hasRange;
            public float min;
            public float max;
            public string[] options = new string[0];
            public string[] optionNames = new string[0];
        }

        [Serializable]
        public struct HierarchyEntry
        {
            public string id;       // Blender name_full (unique)
            public string name;
            public string parent;   // id of the parent, "" for roots
            public string type;     // MESH, EMPTY, LIGHT…
            public bool content;    // produces something by itself (geometry, light, camera, instances, user props)
            public bool skipped;    // left out by visibility settings (render-disabled / hidden)
        }

        /// <summary>Every object of the Blender view layer, before filtering (drives the Hierarchy tab).</summary>
        public List<HierarchyEntry> hierarchy = new List<HierarchyEntry>();
        public int excludedCount, emptySkippedCount;

        public string blenderVersion;
        public string exporterVersion;
        public string sourceFile;
        public string sceneName;
        public string[] scenes = new string[0];
        public int frame;
        public float importSeconds;
        public int nodeCount, meshCount, materialCount, textureCount, lightCount, cameraCount, instanceCount, splineCount;
        public List<string> warnings = new List<string>();
        public List<GNParam> gnParams = new List<GNParam>();
        public List<string> materialNames = new List<string>();
        /// <summary>GUID of the Unity material each Blender material came from (Unity → Blender export), "" if unknown. Parallel to materialNames.</summary>
        public List<string> materialAssetGuids = new List<string>();
    }
}
