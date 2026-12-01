using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace BlendScene.Editor
{
    /// <summary>
    /// Blender lights -> Unity lights.
    ///
    /// Intensity conversion (derivation in Documentation~/README.md):
    ///   Built-in / URP (Unity light units = pi x radiometric):
    ///     point & spot  I = P / (4 pi^2)        P in Blender Watts
    ///     sun           I = S / pi              S in Blender W/m^2 (Strength)
    ///     area          I = P / (pi^2 A)        A = emitter area in m^2 (baked only)
    ///   HDRP (physical, 683 lm/W, same as Blender's glTF exporter):
    ///     point/spot/area lumen = 683 P,   sun lux = 683 S
    /// Each importer exposes multipliers to calibrate against a reference render.
    /// </summary>
    public static class LightBuilder
    {
        const float LmPerW = 683f;

        public static void Build(GameObject go, Dictionary<string, object> d, BlendSceneImporter s, float sceneScale)
        {
            var light = go.AddComponent<Light>();
            string type = J.Str(d, "type");
            float power = J.F(d, "power");
            var c = J.Floats(d, "color");
            var linear = new Color(c.Length > 0 ? c[0] : 1, c.Length > 1 ? c[1] : 1, c.Length > 2 ? c[2] : 1, 1);
            float maxc = linear.maxColorComponent;
            if (maxc > 1f) { linear /= maxc; power *= maxc; }
            linear.a = 1;
            var pipeline = MaterialFactory.DetectPipeline();
            bool hdrp = pipeline == PipelineKind.HDRP;

            float intensity;
            switch (type)
            {
                case "SUN":
                    light.type = LightType.Directional;
                    intensity = (hdrp ? power * LmPerW : power / Mathf.PI) * s.sunLightScale;
                    break;
                case "SPOT":
                    light.type = LightType.Spot;
                    float angle = Mathf.Clamp(J.F(d, "spotAngle", 45f), 1f, 179f);
                    light.spotAngle = angle;
                    light.innerSpotAngle = Mathf.Clamp(angle * (1f - Mathf.Clamp01(J.F(d, "spotBlend"))), 0f, angle);
                    intensity = (hdrp ? power * LmPerW : power / (4f * Mathf.PI * Mathf.PI)) * s.punctualLightScale;
                    break;
                case "AREA":
                {
                    var size = J.Floats(d, "size");
                    string shape = J.Str(d, "shape");
                    float area = Mathf.Max(1e-6f, J.F(d, "area", 1f));
                    bool disc = shape == "DISK" || shape == "ELLIPSE";
                    light.type = disc ? LightType.Disc : LightType.Rectangle;
                    if (size.Length == 2)
                        light.areaSize = disc ? new Vector2(size[0] * 0.5f, size[0] * 0.5f) * sceneScale : new Vector2(size[0], size[1]) * sceneScale;
                    if (!hdrp) light.lightmapBakeType = LightmapBakeType.Baked; // realtime area lights are HDRP only
                    intensity = (hdrp ? power * LmPerW : power / (Mathf.PI * Mathf.PI * area)) * s.areaLightScale;
                    break;
                }
                default:
                    light.type = LightType.Point;
                    intensity = (hdrp ? power * LmPerW : power / (4f * Mathf.PI * Mathf.PI)) * s.punctualLightScale;
                    break;
            }

            light.shadows = J.B(d, "shadows", true) ? LightShadows.Soft : LightShadows.None;
            if (light.type == LightType.Point || light.type == LightType.Spot)
            {
                float range = J.F(d, "range");
                if (range <= 0f)
                {
                    // distance where the (non-HDRP) intensity falls below ~1/200
                    float i0 = hdrp ? power / (4f * Mathf.PI * Mathf.PI) : intensity;
                    range = Mathf.Clamp(Mathf.Sqrt(Mathf.Max(i0, 0f) * 200f), 0.5f, 1000f);
                }
                light.range = range * sceneScale;
            }

            if (hdrp)
            {
                light.color = linear.gamma;
                ApplyHDRP(go, light, type, intensity);
            }
            else if (GraphicsSettings.lightsUseLinearIntensity)
            {
                light.color = linear.gamma;
                light.intensity = intensity;
            }
            else
            {
                // Built-in gamma-intensity mode: final = (color * intensity).linear
                light.color = linear.gamma;
                light.intensity = Mathf.LinearToGammaSpace(intensity);
            }
        }

        static void ApplyHDRP(GameObject go, Light light, string type, float value)
        {
            string unitName = type == "SUN" ? "Lux" : "Lumen";
            // Unity 6.x core API: Light.lightUnit + Light.intensity
            var unitProp = typeof(Light).GetProperty("lightUnit", BindingFlags.Instance | BindingFlags.Public);
            var hdType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("UnityEngine.Rendering.HighDefinition.HDAdditionalLightData", false))
                .FirstOrDefault(t => t != null);
            Component hd = null;
            if (hdType != null) hd = go.GetComponent(hdType) ?? go.AddComponent(hdType);

            if (unitProp != null)
            {
                try
                {
                    unitProp.SetValue(light, Enum.Parse(unitProp.PropertyType, unitName));
                    light.intensity = value;
                    return;
                }
                catch (Exception) { /* fall back to HDAdditionalLightData */ }
            }
            if (hd != null)
            {
                var m = hdType.GetMethods(BindingFlags.Instance | BindingFlags.Public)
                    .FirstOrDefault(x => x.Name == "SetIntensity" && x.GetParameters().Length == 2 && x.GetParameters()[1].ParameterType.IsEnum);
                if (m != null)
                {
                    var unit = Enum.Parse(m.GetParameters()[1].ParameterType, unitName);
                    m.Invoke(hd, new object[] { value, unit });
                    return;
                }
            }
            light.intensity = value;
        }
    }
}
