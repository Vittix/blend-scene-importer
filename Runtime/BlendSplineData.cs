using System;
using System.Collections.Generic;
using UnityEngine;

namespace BlendScene
{
    /// <summary>
    /// Raw Blender curve data. Always added for curve objects so scripts can read the
    /// exact control points; when the com.unity.splines package is installed a
    /// SplineContainer is created as well.
    /// Tangents are offsets from the knot (in local space), like Unity Splines' BezierKnot.
    /// </summary>
    [AddComponentMenu("")]
    public sealed class BlendSplineData : MonoBehaviour
    {
        public enum Kind { Bezier, Poly, Nurbs, CatmullRom }

        [Serializable]
        public class Spline
        {
            public Kind kind;
            public bool closed;
            public Vector3[] points = new Vector3[0];
            public Vector3[] tangentsIn = new Vector3[0];
            public Vector3[] tangentsOut = new Vector3[0];

            /// <summary>Samples the spline (Bezier exact, others linear between points).</summary>
            public Vector3 Evaluate(float t)
            {
                int n = points.Length;
                if (n == 0) return Vector3.zero;
                if (n == 1) return points[0];
                int segs = closed ? n : n - 1;
                t = Mathf.Clamp01(t) * segs;
                int i = Mathf.Min(Mathf.FloorToInt(t), segs - 1);
                float u = t - i;
                int j = (i + 1) % n;
                if (kind == Kind.Bezier && tangentsOut.Length == n && tangentsIn.Length == n)
                {
                    Vector3 p0 = points[i], p1 = p0 + tangentsOut[i], p3 = points[j], p2 = p3 + tangentsIn[j];
                    float v = 1 - u;
                    return v * v * v * p0 + 3 * v * v * u * p1 + 3 * v * u * u * p2 + u * u * u * p3;
                }
                return Vector3.LerpUnclamped(points[i], points[j], u);
            }
        }

        public List<Spline> splines = new List<Spline>();

        void OnDrawGizmosSelected()
        {
            Gizmos.color = Color.yellow;
            Gizmos.matrix = transform.localToWorldMatrix;
            foreach (var s in splines)
            {
                int steps = Mathf.Max(8, s.points.Length * 12);
                var prev = s.Evaluate(0);
                for (int k = 1; k <= steps; k++)
                {
                    var p = s.Evaluate(k / (float)steps);
                    Gizmos.DrawLine(prev, p);
                    prev = p;
                }
            }
        }
    }
}
