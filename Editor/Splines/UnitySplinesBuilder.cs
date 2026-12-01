#if BLENDSCENE_SPLINES
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Splines;

namespace BlendScene.Editor
{
    /// <summary>Creates a SplineContainer from Blender curves (compiled only when com.unity.splines 2.x is installed).</summary>
    public sealed class UnitySplinesBuilder : ISplineBuilder
    {
        public void Build(GameObject go, BlendSplineData data)
        {
            var container = go.AddComponent<SplineContainer>();
            bool first = true;
            foreach (var s in data.splines)
            {
                var spline = new Spline();
                int n = s.points.Length;
                for (int i = 0; i < n; i++)
                {
                    float3 p = s.points[i];
                    switch (s.kind)
                    {
                        case BlendSplineData.Kind.Bezier:
                            float3 tin = i < s.tangentsIn.Length ? (float3)s.tangentsIn[i] : float3.zero;
                            float3 tout = i < s.tangentsOut.Length ? (float3)s.tangentsOut[i] : float3.zero;
                            spline.Add(new BezierKnot(p, tin, tout, quaternion.identity), TangentMode.Broken);
                            break;
                        case BlendSplineData.Kind.Poly:
                            spline.Add(new BezierKnot(p), TangentMode.Linear);
                            break;
                        default: // NURBS / Catmull-Rom approximated
                            spline.Add(new BezierKnot(p), TangentMode.AutoSmooth);
                            break;
                    }
                }
                spline.Closed = s.closed;
                if (first)
                {
                    container.Spline = spline;
                    first = false;
                }
                else
                {
                    container.AddSpline(spline);
                }
            }
        }
    }
}
#endif
