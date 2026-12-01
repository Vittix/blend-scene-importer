using System;
using System.Collections.Generic;
using UnityEngine;

namespace BlendScene
{
    /// <summary>
    /// Keeps the Blender identity and custom properties of an imported object.
    /// Custom properties are stored as JSON text so any Blender value type survives.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("")]
    public sealed class BlendObjectInfo : MonoBehaviour
    {
        [Serializable]
        public struct Property
        {
            public string key;
            [Tooltip("Value encoded as JSON (numbers, strings, arrays, objects).")]
            public string json;
        }

        public string blenderName;
        public string blenderId;
        public string blenderType;
        public List<Property> properties = new List<Property>();

        public bool TryGetJson(string key, out string json)
        {
            foreach (var p in properties)
            {
                if (p.key == key) { json = p.json; return true; }
            }
            json = null;
            return false;
        }

        public string GetString(string key, string fallback = null)
        {
            if (!TryGetJson(key, out var j) || string.IsNullOrEmpty(j)) return fallback;
            j = j.Trim();
            if (j.Length >= 2 && j[0] == '"' && j[j.Length - 1] == '"')
                return j.Substring(1, j.Length - 2).Replace("\\\"", "\"").Replace("\\\\", "\\");
            return j;
        }

        public float GetFloat(string key, float fallback = 0f)
        {
            var s = GetString(key);
            if (s == null) return fallback;
            if (s == "true") return 1f;
            if (s == "false") return 0f;
            return float.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var f) ? f : fallback;
        }

        public int GetInt(string key, int fallback = 0) => Mathf.RoundToInt(GetFloat(key, fallback));

        public bool GetBool(string key, bool fallback = false)
        {
            var s = GetString(key);
            if (s == null) return fallback;
            if (s == "true") return true;
            if (s == "false") return false;
            return GetFloat(key, fallback ? 1 : 0) != 0f;
        }
    }
}
