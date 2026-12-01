using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace BlendScene
{
    /// <summary>
    /// Draws many copies of one mesh (Geometry Nodes / particle / collection instances)
    /// with GPU instancing. Works in Edit and Play mode, in Built-in, URP and HDRP.
    /// Matrices are relative to this transform.
    /// </summary>
    [ExecuteAlways]
    [AddComponentMenu("Blend Scene/Instanced Renderer")]
    public sealed class BlendInstancedRenderer : MonoBehaviour
    {
        public Mesh mesh;
        public Material[] materials = new Material[0];
        [HideInInspector] public Matrix4x4[] localMatrices = new Matrix4x4[0];
        public ShadowCastingMode shadowCasting = ShadowCastingMode.On;
        public bool receiveShadows = true;
        [Tooltip("Rendering layer mask (SRP).")]
        public uint renderingLayerMask = 1;

        const int Batch = 1023;

        Matrix4x4[] _world;
        Matrix4x4 _lastL2W;
        Bounds _bounds;
        bool _dirty = true;

        public int InstanceCount => localMatrices != null ? localMatrices.Length : 0;

        public void SetDirty() => _dirty = true;

        void OnEnable()
        {
            _dirty = true;
            RenderPipelineManager.beginCameraRendering += OnBeginCameraSRP;
            Camera.onPreCull += OnPreCullBuiltin;
        }

        void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCameraSRP;
            Camera.onPreCull -= OnPreCullBuiltin;
        }

        void OnValidate() => _dirty = true;

        void Refresh()
        {
            var l2w = transform.localToWorldMatrix;
            if (!_dirty && l2w == _lastL2W && _world != null) return;
            _lastL2W = l2w;
            _dirty = false;
            int n = InstanceCount;
            if (_world == null || _world.Length != n) _world = new Matrix4x4[n];
            if (n == 0 || mesh == null) { _bounds = new Bounds(transform.position, Vector3.zero); return; }
            var mb = mesh.bounds;
            Vector3 min = Vector3.positiveInfinity, max = Vector3.negativeInfinity;
            float ext = mb.extents.magnitude;
            for (int i = 0; i < n; i++)
            {
                var w = l2w * localMatrices[i];
                _world[i] = w;
                var c = w.MultiplyPoint3x4(mb.center);
                float s = Mathf.Max(w.GetColumn(0).magnitude, Mathf.Max(w.GetColumn(1).magnitude, w.GetColumn(2).magnitude)) * ext;
                var e = new Vector3(s, s, s);
                min = Vector3.Min(min, c - e);
                max = Vector3.Max(max, c + e);
            }
            _bounds = new Bounds((min + max) * 0.5f, max - min);
        }

        void OnBeginCameraSRP(ScriptableRenderContext ctx, Camera cam) => Draw(cam);

        void OnPreCullBuiltin(Camera cam)
        {
            if (GraphicsSettings.currentRenderPipeline == null) Draw(cam);
        }

        void Draw(Camera cam)
        {
            if (!isActiveAndEnabled || mesh == null || materials == null || InstanceCount == 0) return;
            if ((cam.cullingMask & (1 << gameObject.layer)) == 0) return;
            Refresh();
            int subs = Mathf.Min(mesh.subMeshCount, materials.Length);
            for (int s = 0; s < subs; s++)
            {
                var mat = materials[s];
                if (mat == null) continue;
                var rp = new RenderParams(mat)
                {
                    camera = cam,
                    layer = gameObject.layer,
                    shadowCastingMode = shadowCasting,
                    receiveShadows = receiveShadows,
                    renderingLayerMask = renderingLayerMask,
                    worldBounds = _bounds,
                };
                for (int start = 0; start < _world.Length; start += Batch)
                {
                    int count = Mathf.Min(Batch, _world.Length - start);
                    Graphics.RenderMeshInstanced(rp, mesh, s, _world, count, start);
                }
            }
        }

        /// <summary>Converts the instances to regular GameObjects (e.g. to edit them by hand).</summary>
        public List<GameObject> Expand()
        {
            var list = new List<GameObject>();
            for (int i = 0; i < InstanceCount; i++)
            {
                var go = new GameObject(mesh != null ? mesh.name + "_" + i : "Instance_" + i);
                go.transform.SetParent(transform, false);
                MatrixUtil.ApplyTo(localMatrices[i], go.transform);
                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                var r = go.AddComponent<MeshRenderer>();
                r.sharedMaterials = materials;
                r.shadowCastingMode = shadowCasting;
                r.receiveShadows = receiveShadows;
                list.Add(go);
            }
            return list;
        }

        void OnDrawGizmosSelected()
        {
            Refresh();
            Gizmos.color = new Color(0.3f, 0.8f, 1f, 0.5f);
            Gizmos.DrawWireCube(_bounds.center, _bounds.size);
        }
    }

    public static class MatrixUtil
    {
        /// <summary>Decomposes a TRS matrix (handles negative scale) into a local transform.</summary>
        public static void ApplyTo(Matrix4x4 m, Transform t)
        {
            Vector3 c0 = m.GetColumn(0), c1 = m.GetColumn(1), c2 = m.GetColumn(2);
            var scale = new Vector3(c0.magnitude, c1.magnitude, c2.magnitude);
            if (Vector3.Dot(Vector3.Cross(c0, c1), c2) < 0f) { scale.x = -scale.x; c0 = -c0; }
            t.localPosition = m.GetColumn(3);
            if (scale.y > 1e-12f && scale.z > 1e-12f)
                t.localRotation = Quaternion.LookRotation(c2 / scale.z, c1 / scale.y);
            else
                t.localRotation = Quaternion.identity;
            t.localScale = scale;
        }
    }
}
