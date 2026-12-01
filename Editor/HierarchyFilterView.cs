using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace BlendScene.Editor
{
    /// <summary>
    /// "Hierarchy" tab of the importer: the Blender object tree with a checkbox per object.
    /// Unchecked objects go to BlendSceneImporter.excludedObjects (they and their children are not exported by Blender).
    /// Drawn with a virtualized list so files with thousands of objects stay responsive.
    /// </summary>
    sealed class HierarchyFilterView
    {
        const float RowHeight = 18f;
        const float ViewHeight = 420f;

        BlendSceneInfo _info;
        List<BlendSceneInfo.HierarchyEntry> _entries;
        Dictionary<string, int> _index;
        List<int>[] _children;
        List<int> _roots;
        int[] _depth;

        readonly HashSet<string> _expanded = new HashSet<string>();
        string _search = "";
        Vector2 _scroll;

        // per-frame state
        bool[] _excluded, _byPattern, _kept;
        readonly List<int> _rows = new List<int>();

        public static bool Matches(string name, IEnumerable<Regex> patterns) => patterns.Any(r => r.IsMatch(name));

        public static Regex Wildcard(string pattern) =>
            new Regex("^" + Regex.Escape(pattern.Trim()).Replace("\\*", ".*").Replace("\\?", ".") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        void Build(BlendSceneInfo info)
        {
            _info = info;
            _entries = info.hierarchy;
            int n = _entries.Count;
            _index = new Dictionary<string, int>(n);
            for (int i = 0; i < n; i++) _index[_entries[i].id] = i;
            _children = new List<int>[n];
            _roots = new List<int>();
            for (int i = 0; i < n; i++)
            {
                if (!string.IsNullOrEmpty(_entries[i].parent) && _index.TryGetValue(_entries[i].parent, out var p))
                    (_children[p] ??= new List<int>()).Add(i);
                else _roots.Add(i);
            }
            int ByName(int a, int b) => EditorUtility.NaturalCompare(_entries[a].name, _entries[b].name);
            _roots.Sort(ByName);
            foreach (var c in _children) c?.Sort(ByName);
            _depth = new int[n];
            var stack = new Stack<int>();
            foreach (var r in _roots) stack.Push(r);
            while (stack.Count > 0)
            {
                var i = stack.Pop();
                if (_children[i] == null) continue;
                foreach (var c in _children[i]) { _depth[c] = _depth[i] + 1; stack.Push(c); }
            }
            _excluded = new bool[n];
            _byPattern = new bool[n];
            _kept = new bool[n];
        }

        static HashSet<string> ReadList(SerializedProperty list)
        {
            var set = new HashSet<string>();
            for (int i = 0; i < list.arraySize; i++)
            {
                var v = list.GetArrayElementAtIndex(i).stringValue;
                if (!string.IsNullOrEmpty(v)) set.Add(v);
            }
            return set;
        }

        static void WriteList(SerializedProperty list, HashSet<string> set)
        {
            var sorted = set.OrderBy(x => x, System.StringComparer.Ordinal).ToList();
            list.arraySize = sorted.Count;
            for (int i = 0; i < sorted.Count; i++) list.GetArrayElementAtIndex(i).stringValue = sorted[i];
        }

        /// <summary>Same rules as the Blender exporter: explicit names / patterns exclude the whole subtree; Skip Empty drops subtrees without content.</summary>
        void Evaluate(HashSet<string> explicitSet, List<Regex> patterns, bool skipEmpty)
        {
            int n = _entries.Count;
            var order = new List<int>(n); // parents before children
            var stack = new Stack<int>();
            for (int r = _roots.Count - 1; r >= 0; r--) stack.Push(_roots[r]);
            while (stack.Count > 0)
            {
                var i = stack.Pop();
                order.Add(i);
                var p = _index.TryGetValue(_entries[i].parent ?? "", out var pi) ? pi : -1;
                var e = _entries[i];
                _byPattern[i] = patterns.Count > 0 && Matches(e.name, patterns);
                _excluded[i] = explicitSet.Contains(e.id) || explicitSet.Contains(e.name) || _byPattern[i] || (p >= 0 && _excluded[p]);
                if (_children[i] != null)
                    for (int c = _children[i].Count - 1; c >= 0; c--) stack.Push(_children[i][c]);
            }
            for (int k = order.Count - 1; k >= 0; k--)
            {
                var i = order[k];
                bool kept = !_excluded[i] && !_entries[i].skipped && (!skipEmpty || _entries[i].content);
                if (!kept && !_excluded[i] && !_entries[i].skipped && _children[i] != null)
                    foreach (var c in _children[i]) if (_kept[c]) { kept = true; break; }
                _kept[i] = kept;
            }
        }

        public void Draw(SerializedObject so, BlendSceneInfo info)
        {
            var objInfo = so.FindProperty("objectInfo");
            var skipEmpty = so.FindProperty("skipEmptyObjects");
            var patternsProp = so.FindProperty("excludePatterns");
            var excludedProp = so.FindProperty("excludedObjects");

            EditorGUILayout.PropertyField(objInfo, new GUIContent("Object Info Components"));
            EditorGUILayout.PropertyField(skipEmpty, new GUIContent("Skip Empty Objects"));
            EditorGUILayout.PropertyField(patternsProp, new GUIContent("Exclude By Name"), true);

            if (info == null || info.hierarchy == null || info.hierarchy.Count == 0)
            {
                EditorGUILayout.HelpBox("Reimport the file once to see its object tree here.", MessageType.Info);
                return;
            }
            if (!ReferenceEquals(info, _info) || _entries == null || _entries.Count != info.hierarchy.Count) Build(info);

            var explicitSet = ReadList(excludedProp);
            var patterns = new List<Regex>();
            for (int i = 0; i < patternsProp.arraySize; i++)
            {
                var p = patternsProp.GetArrayElementAtIndex(i).stringValue;
                if (!string.IsNullOrWhiteSpace(p)) patterns.Add(Wildcard(p));
            }
            Evaluate(explicitSet, patterns, skipEmpty.boolValue);

            int total = _entries.Count, kept = _kept.Count(k => k);
            EditorGUILayout.Space(2);
            EditorGUILayout.HelpBox($"{kept} of {total} objects will be imported " +
                $"({_excluded.Count(x => x)} excluded, {total - kept - _excluded.Count(x => x)} empty or hidden). " +
                "Changes take effect on Apply.", MessageType.None);

            using (new EditorGUILayout.HorizontalScope())
            {
                _search = EditorGUILayout.TextField(_search, EditorStyles.toolbarSearchField);
                if (GUILayout.Button("Expand", EditorStyles.miniButtonLeft, GUILayout.Width(56)))
                    for (int i = 0; i < total; i++) if (_children[i] != null) _expanded.Add(_entries[i].id);
                if (GUILayout.Button("Collapse", EditorStyles.miniButtonMid, GUILayout.Width(60))) _expanded.Clear();
                if (GUILayout.Button(new GUIContent("Include All", "Clear the list of unchecked objects (patterns stay)."), EditorStyles.miniButtonRight, GUILayout.Width(74)))
                {
                    explicitSet.Clear();
                    WriteList(excludedProp, explicitSet);
                }
            }

            // visible rows
            _rows.Clear();
            bool searching = !string.IsNullOrWhiteSpace(_search);
            if (searching)
            {
                var q = _search.Trim();
                for (int i = 0; i < total; i++)
                    if (_entries[i].name.IndexOf(q, System.StringComparison.OrdinalIgnoreCase) >= 0) _rows.Add(i);
            }
            else
            {
                var stack = new Stack<int>();
                for (int r = _roots.Count - 1; r >= 0; r--) stack.Push(_roots[r]);
                while (stack.Count > 0)
                {
                    var i = stack.Pop();
                    _rows.Add(i);
                    if (_children[i] != null && _expanded.Contains(_entries[i].id))
                        for (int c = _children[i].Count - 1; c >= 0; c--) stack.Push(_children[i][c]);
                }
            }

            _scroll = EditorGUILayout.BeginScrollView(_scroll, GUILayout.Height(ViewHeight));
            var area = GUILayoutUtility.GetRect(10f, _rows.Count * RowHeight, GUILayout.ExpandWidth(true));
            int first = Mathf.Max(0, Mathf.FloorToInt(_scroll.y / RowHeight));
            int last = Mathf.Min(_rows.Count, first + Mathf.CeilToInt(ViewHeight / RowHeight) + 2);
            bool changed = false;
            for (int r = first; r < last; r++)
            {
                int i = _rows[r];
                var e = _entries[i];
                var row = new Rect(area.x, area.y + r * RowHeight, area.width, RowHeight);
                float indent = searching ? 0f : _depth[i] * 14f;
                var x = row.x + indent;

                if (!searching && _children[i] != null)
                {
                    bool open = _expanded.Contains(e.id);
                    bool now = EditorGUI.Foldout(new Rect(x, row.y, 14f, RowHeight), open, GUIContent.none, true);
                    if (now != open) { if (now) _expanded.Add(e.id); else _expanded.Remove(e.id); }
                }
                x += 14f;

                int pi = _index.TryGetValue(e.parent ?? "", out var pIdx) ? pIdx : -1;
                bool parentExcluded = pi >= 0 && _excluded[pi];
                bool explicitOff = explicitSet.Contains(e.id) || explicitSet.Contains(e.name);
                using (new EditorGUI.DisabledScope(parentExcluded || (_byPattern[i] && !explicitOff)))
                {
                    bool on = EditorGUI.Toggle(new Rect(x, row.y, 16f, RowHeight), !_excluded[i]);
                    if (on == _excluded[i]) // toggled
                    {
                        if (on) { explicitSet.Remove(e.id); explicitSet.Remove(e.name); }
                        else explicitSet.Add(e.id);
                        changed = true;
                    }
                }
                x += 18f;

                var label = searching ? PathOf(i) : e.name;
                string tag = _excluded[i] ? (_byPattern[i] ? "pattern" : parentExcluded ? "" : "excluded")
                    : e.skipped ? "hidden" : !_kept[i] ? "empty" : "";
                var style = _kept[i] ? EditorStyles.label : EditorStyles.miniLabel;
                var typeW = 70f;
                var nameRect = new Rect(x, row.y, row.xMax - x - typeW - 4f, RowHeight);
                var old = GUI.color;
                if (!_kept[i]) GUI.color = new Color(old.r, old.g, old.b, 0.55f);
                EditorGUI.LabelField(nameRect, new GUIContent(label + (tag.Length > 0 ? "  (" + tag + ")" : ""), e.id), style);
                EditorGUI.LabelField(new Rect(row.xMax - typeW, row.y, typeW, RowHeight), e.type, EditorStyles.miniLabel);
                GUI.color = old;
            }
            EditorGUILayout.EndScrollView();

            if (changed) WriteList(excludedProp, explicitSet);
        }

        string PathOf(int i)
        {
            var parts = new List<string>();
            for (int k = i, guard = 0; k >= 0 && guard < 256; guard++)
            {
                parts.Add(_entries[k].name);
                k = _index.TryGetValue(_entries[k].parent ?? "", out var p) ? p : -1;
            }
            parts.Reverse();
            return string.Join(" / ", parts);
        }
    }
}
