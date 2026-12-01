using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;
using UnityEngine.Rendering;

namespace BlendScene.Editor
{
    public enum PipelineKind { BuiltIn, URP, HDRP, Custom }

    /// <summary>Creates Lit materials for the active render pipeline from Blender Principled BSDF data.</summary>
    public sealed class MaterialFactory
    {
        readonly AssetImportContext _ctx;
        public PipelineKind Pipeline { get; }
        readonly Shader _shader;

        public static PipelineKind DetectPipeline()
        {
            var rp = GraphicsSettings.currentRenderPipeline;
            if (rp == null) return PipelineKind.BuiltIn;
            var n = rp.GetType().FullName ?? "";
            if (n.Contains("Universal")) return PipelineKind.URP;
            if (n.Contains("HighDefinition")) return PipelineKind.HDRP;
            return PipelineKind.Custom;
        }

        public const string VertexColorShaderName = "BlendScene/Lit Vertex Color";
        readonly Shader _vertexColorShader;
        readonly bool _useVertexColorShader;
        public readonly List<string> Warnings = new List<string>();

        public MaterialFactory(AssetImportContext ctx, bool useVertexColorShader = true)
        {
            _ctx = ctx;
            _useVertexColorShader = useVertexColorShader;
            var vcs = Shader.Find(VertexColorShaderName);
            if (vcs != null && vcs.isSupported) _vertexColorShader = vcs;
            Pipeline = DetectPipeline();
            switch (Pipeline)
            {
                case PipelineKind.URP: _shader = Shader.Find("Universal Render Pipeline/Lit"); break;
                case PipelineKind.HDRP: _shader = Shader.Find("HDRP/Lit"); break;
                case PipelineKind.BuiltIn: _shader = Shader.Find("Standard"); break;
            }
            if (_shader == null && GraphicsSettings.currentRenderPipeline != null)
                _shader = GraphicsSettings.currentRenderPipeline.defaultShader;
            if (_shader == null) _shader = Shader.Find("Standard");
        }

        static Color Gamma(float[] c, float alpha)
        {
            var col = new Color(c.Length > 0 ? c[0] : 1, c.Length > 1 ? c[1] : 1, c.Length > 2 ? c[2] : 1, 1f).gamma;
            col.a = alpha;
            return col;
        }

        static Texture2D Tex(Dictionary<string, object> maps, string key, List<Texture2D> textures)
        {
            if (!J.Has(maps, key)) return null;
            int i = J.I(maps, key, -1);
            return i >= 0 && i < textures.Count ? textures[i] : null;
        }

        public Material Create(Dictionary<string, object> md, List<Texture2D> textures)
        {
            var shader = _shader;
            if (J.Has(md, "vertexColor"))
            {
                bool supportedPipeline = Pipeline == PipelineKind.URP || Pipeline == PipelineKind.BuiltIn;
                if (_useVertexColorShader && supportedPipeline && _vertexColorShader != null)
                    shader = _vertexColorShader;
                else
                    Warnings.Add($"Material '{J.Str(md, "name")}' multiplies Base Color by vertex color '{J.Str(md, "vertexColor")}': " +
                                 (supportedPipeline ? "vertex color shader unavailable, using Lit (vertex colors ignored)." : "not supported on this pipeline, vertex colors ignored."));
            }
            var mat = new Material(shader) { name = J.Str(md, "name", "Material"), enableInstancing = true };
            var maps = J.Obj(md, "maps") ?? new Dictionary<string, object>();
            var bc = J.Floats(md, "baseColor");
            float alpha = bc.Length > 3 ? bc[3] : 1f;
            Color baseColor = Gamma(bc, alpha);
            float metallic = Mathf.Clamp01(J.F(md, "metallic"));
            float smoothness = 1f - Mathf.Clamp01(J.F(md, "roughness", 0.5f));
            var em = J.Floats(md, "emission");
            Color emission = em.Length >= 3 ? new Color(em[0], em[1], em[2], 1f) : Color.black; // linear HDR
            var baseTex = Tex(maps, "base", textures);
            var maskTex = Tex(maps, "mask", textures);
            var normalTex = Tex(maps, "normal", textures);
            var emisTex = Tex(maps, "emission", textures);
            float normalScale = J.F(md, "normalScale", 1f);
            string blend = J.Str(md, "blend", "opaque");
            float cutoff = J.F(md, "alphaCutoff", 0.5f);
            bool doubleSided = J.B(md, "doubleSided");
            bool hasEmission = emisTex != null || emission.maxColorComponent > 1e-4f;

            switch (Pipeline)
            {
                case PipelineKind.URP:
                    SetupURP(mat, baseColor, baseTex, metallic, smoothness, maskTex, normalTex, normalScale, emission, emisTex, hasEmission, blend, cutoff, doubleSided);
                    break;
                case PipelineKind.HDRP:
                    SetupHDRP(mat, baseColor, baseTex, metallic, smoothness, maskTex, normalTex, normalScale, emission, emisTex, hasEmission, blend, cutoff, doubleSided);
                    break;
                default:
                    SetupStandard(mat, baseColor, baseTex, metallic, smoothness, maskTex, normalTex, normalScale, emission, emisTex, hasEmission, blend, cutoff);
                    break;
            }
            if (hasEmission) mat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.BakedEmissive;
            return mat;
        }

        // ------------------------------------------------------------------ custom shader profiles
        /// <summary>
        /// Creates a material with a custom shader described by a profile.
        /// The Blender mask texture has metallic in R and smoothness in A; deriveChannel(maskIndex, from, to)
        /// returns a texture with the 'from' channel copied where the shader reads it.
        /// </summary>
        public Material CreateWithProfile(Dictionary<string, object> md, ShaderProfile p, List<Texture2D> textures,
            Func<int, TexChannel, TexChannel, Texture2D> deriveChannel, Func<Texture2D> white)
        {
            var shader = p.Resolve();
            string name = J.Str(md, "name", "Material");
            if (shader == null)
            {
                Warnings.Add($"Material '{name}': shader '{p.DisplayName}' not found in the project, pipeline Lit used.");
                return null;
            }
            var mat = new Material(shader) { name = name, enableInstancing = true };
            var maps = J.Obj(md, "maps") ?? new Dictionary<string, object>();
            var bc = J.Floats(md, "baseColor");
            float alpha = bc.Length > 3 ? bc[3] : 1f;
            float metallic = Mathf.Clamp01(J.F(md, "metallic"));
            float smoothness = 1f - Mathf.Clamp01(J.F(md, "roughness", 0.5f));

            SetTex(mat, p.baseMap, Tex(maps, "base", textures));
            if (!string.IsNullOrEmpty(p.baseColor)) SetC(mat, p.baseColor, Gamma(bc, alpha));

            int mask = J.Has(maps, "mask") ? J.I(maps, "mask") : -1;
            if (!string.IsNullOrEmpty(p.metallicMap))
            {
                if (mask >= 0)
                {
                    SetTex(mat, p.metallicMap, p.metallicChannel == TexChannel.R ? textures[mask] : deriveChannel(mask, TexChannel.R, p.metallicChannel));
                }
                else if (p.mapsDefaultBlack) SetTex(mat, p.metallicMap, white());
            }
            if (!string.IsNullOrEmpty(p.smoothnessMap))
            {
                if (mask >= 0)
                {
                    SetTex(mat, p.smoothnessMap, p.smoothnessChannel == TexChannel.A ? textures[mask] : deriveChannel(mask, TexChannel.A, p.smoothnessChannel));
                }
                else if (p.mapsDefaultBlack && p.smoothnessMap != p.metallicMap) SetTex(mat, p.smoothnessMap, white());
            }
            if (mask >= 0 && !p.valuesMultiplyMaps && (metallic < 0.999f || smoothness < 0.999f))
                Warnings.Add($"Material '{name}': metallic x{metallic:0.##} / smoothness x{smoothness:0.##} scale on the mask is not applied ('{p.DisplayName}' ignores values when a map is set).");
            if (!string.IsNullOrEmpty(p.metallic)) SetF(mat, p.metallic, metallic);
            if (!string.IsNullOrEmpty(p.smoothness)) SetF(mat, p.smoothness, smoothness);

            var normalTex = Tex(maps, "normal", textures);
            if (normalTex != null)
            {
                SetTex(mat, p.normalMap, normalTex);
                if (!string.IsNullOrEmpty(p.normalScale)) SetF(mat, p.normalScale, J.F(md, "normalScale", 1f));
                if (string.IsNullOrEmpty(p.normalMap)) Warnings.Add($"Material '{name}': normal map ignored (no normal input in '{p.DisplayName}' profile).");
            }

            var em = J.Floats(md, "emission");
            var emission = em.Length >= 3 ? new Color(em[0], em[1], em[2], 1f) : Color.black; // linear HDR
            var emisTex = Tex(maps, "emission", textures);
            bool hasEmission = emisTex != null || emission.maxColorComponent > 1e-4f;
            if (emisTex != null) SetTex(mat, p.emissionMap, emisTex);
            if (hasEmission)
            {
                if (!string.IsNullOrEmpty(p.emissionColor))
                {
                    if (!string.IsNullOrEmpty(p.emissionIntensity))
                    {
                        float k = emission.maxColorComponent;
                        SetC(mat, p.emissionColor, k > 0 ? emission / k : Color.black);
                        SetF(mat, p.emissionIntensity, k);
                    }
                    else SetC(mat, p.emissionColor, emission);
                }
                if (string.IsNullOrEmpty(p.emissionMap) && string.IsNullOrEmpty(p.emissionColor))
                    Warnings.Add($"Material '{name}': emission ignored (no emission input in '{p.DisplayName}' profile).");
                mat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.BakedEmissive;
            }

            string blend = J.Str(md, "blend", "opaque");
            float cutoff = J.F(md, "alphaCutoff", 0.5f);
            if (!string.IsNullOrEmpty(p.alphaCutoff) && (blend == "clip" || p.alwaysAlphaClip))
            {
                SetF(mat, p.alphaCutoff, blend == "clip" ? cutoff : 0.5f);
                if (p.alphaCutoff == "_AlphaClip" && blend == "clip" && cutoff < 0.5f && Pipeline == PipelineKind.URP)
                    Warnings.Add($"Material '{name}': alpha threshold {cutoff:0.##} is stored in '_AlphaClip', the same property URP uses as the Alpha Clipping toggle: values below 0.5 may switch clipping off. Consider renaming the Shader Graph property (e.g. _AlphaClipThreshold).");
            }
            if (blend == "blend") Warnings.Add($"Material '{name}' is transparent in Blender; '{p.DisplayName}' is used as authored (opaque/clip).");
            if (J.B(md, "doubleSided") && !string.IsNullOrEmpty(p.cull)) SetF(mat, p.cull, (float)CullMode.Off);
            if (J.Has(md, "vertexColor") && !p.supportsVertexColor)
                Warnings.Add($"Material '{name}' multiplies Base Color by vertex color '{J.Str(md, "vertexColor")}' in Blender, but '{p.DisplayName}' ignores vertex colors.");

            ApplyPassThrough(mat, J.Obj(md, "props"), p.passThroughOtherProperties ? null : p.MappedProperties());
            if (Pipeline == PipelineKind.URP) ApplyUrpKeywords(mat);
            return mat;
        }

        /// <summary>Sets Blender material custom properties named like shader properties (_Name) on the Unity material.</summary>
        public void ApplyPassThrough(Material mat, Dictionary<string, object> props, HashSet<string> onlyThese = null)
        {
            if (props == null) return;
            var sh = mat.shader;
            foreach (var kv in props)
            {
                if (onlyThese != null && !onlyThese.Contains(kv.Key)) continue;
                int i = sh.FindPropertyIndex(kv.Key);
                if (i < 0) continue;
                var v = J.Floats(kv.Value);
                float f = kv.Value is List<object> ? (v.Length > 0 ? v[0] : 0f) : (float)J.Num(kv.Value);
                switch (sh.GetPropertyType(i))
                {
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range:
                        mat.SetFloat(kv.Key, f);
                        break;
                    case ShaderPropertyType.Int:
                        mat.SetInteger(kv.Key, Mathf.RoundToInt(f));
                        break;
                    case ShaderPropertyType.Vector:
                        mat.SetVector(kv.Key, new Vector4(v.Length > 0 ? v[0] : f, v.Length > 1 ? v[1] : 0, v.Length > 2 ? v[2] : 0, v.Length > 3 ? v[3] : 0));
                        break;
                    case ShaderPropertyType.Color:
                        mat.SetColor(kv.Key, new Color(v.Length > 0 ? v[0] : f, v.Length > 1 ? v[1] : f, v.Length > 2 ? v[2] : f, v.Length > 3 ? v[3] : 1));
                        break;
                }
            }
        }

        static void SetTex(Material m, string prop, Texture t)
        {
            if (t != null && !string.IsNullOrEmpty(prop) && m.HasProperty(prop)) m.SetTexture(prop, t);
        }

        static void SetF(Material m, string prop, float v)
        {
            if (!string.IsNullOrEmpty(prop) && m.HasProperty(prop)) m.SetFloat(prop, v);
        }

        static void SetC(Material m, string prop, Color c)
        {
            if (!string.IsNullOrEmpty(prop) && m.HasProperty(prop)) m.SetColor(prop, c);
        }

        // ------------------------------------------------------------------ URP
        static void SetupURP(Material m, Color baseColor, Texture2D baseTex, float metallic, float smoothness, Texture2D mask,
            Texture2D normal, float normalScale, Color emission, Texture2D emisTex, bool hasEmission, string blend, float cutoff, bool doubleSided)
        {
            SetF(m, "_WorkflowMode", 1f);
            SetC(m, "_BaseColor", baseColor);
            SetC(m, "_Color", baseColor);
            SetTex(m, "_BaseMap", baseTex);
            SetTex(m, "_MainTex", baseTex);
            SetF(m, "_Metallic", metallic);
            SetF(m, "_Smoothness", smoothness);
            SetF(m, "_SmoothnessTextureChannel", 0f);
            if (mask != null)
            {
                SetTex(m, "_MetallicGlossMap", mask);
                m.EnableKeyword("_METALLICSPECGLOSSMAP");
            }
            if (normal != null)
            {
                SetTex(m, "_BumpMap", normal);
                SetF(m, "_BumpScale", normalScale);
                m.EnableKeyword("_NORMALMAP");
            }
            if (hasEmission)
            {
                SetC(m, "_EmissionColor", emission);
                SetTex(m, "_EmissionMap", emisTex);
                m.EnableKeyword("_EMISSION");
            }
            SetF(m, "_Cull", doubleSided ? (float)CullMode.Off : (float)CullMode.Back);

            SetF(m, "_ReceiveShadows", 1f);
            if (hasEmission) m.globalIlluminationFlags = MaterialGlobalIlluminationFlags.BakedEmissive;

            switch (blend)
            {
                case "clip":
                    SetF(m, "_AlphaClip", 1f);
                    SetF(m, "_Cutoff", cutoff);
                    m.EnableKeyword("_ALPHATEST_ON");
                    m.SetOverrideTag("RenderType", "TransparentCutout");
                    m.renderQueue = (int)RenderQueue.AlphaTest;
                    break;
                case "blend":
                    SetF(m, "_Surface", 1f);
                    SetF(m, "_Blend", 0f);
                    SetF(m, "_SrcBlend", (float)BlendMode.SrcAlpha);
                    SetF(m, "_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                    SetF(m, "_SrcBlendAlpha", (float)BlendMode.One);
                    SetF(m, "_DstBlendAlpha", (float)BlendMode.OneMinusSrcAlpha);
                    SetF(m, "_ZWrite", 0f);
                    m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                    m.SetOverrideTag("RenderType", "Transparent");
                    m.renderQueue = (int)RenderQueue.Transparent;
                    m.SetShaderPassEnabled("DepthOnly", false);
                    break;
                default:
                    SetF(m, "_Surface", 0f);
                    m.SetOverrideTag("RenderType", "Opaque");
                    m.renderQueue = -1;
                    break;
            }
            ApplyUrpKeywords(m);
        }

        static System.Reflection.MethodInfo s_UrpSetKeywords, s_UrpLitKeywords;
        static bool s_UrpSearched;

        /// <summary>
        /// Lets URP derive keywords, blend state, render queue and passes from the properties, exactly as
        /// the URP Lit inspector does (BaseShaderGUI.SetMaterialKeywords + LitGUI.SetMaterialKeywords).
        /// The manual setup above stays as a fallback if the URP editor API is not found.
        /// </summary>
        internal static void ApplyUrpKeywords(Material m)
        {
            if (!s_UrpSearched)
            {
                s_UrpSearched = true;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name != "Unity.RenderPipelines.Universal.Editor") continue;
                    var baseGui = asm.GetType("UnityEditor.BaseShaderGUI");
                    s_UrpSetKeywords = baseGui?.GetMethod("SetMaterialKeywords", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                        null, new[] { typeof(Material), typeof(Action<Material>), typeof(Action<Material>) }, null);
                    var litGui = asm.GetType("UnityEditor.Rendering.Universal.ShaderGUI.LitGUI");
                    s_UrpLitKeywords = litGui?.GetMethod("SetMaterialKeywords", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                        null, new[] { typeof(Material) }, null);
                }
            }
            if (s_UrpSetKeywords == null) return;
            try
            {
                Action<Material> lit = s_UrpLitKeywords != null
                    ? (Action<Material>)Delegate.CreateDelegate(typeof(Action<Material>), s_UrpLitKeywords)
                    : null;
                s_UrpSetKeywords.Invoke(null, new object[] { m, lit, null });
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Blend Scene Importer] URP keyword setup failed, manual setup kept: " + e.Message);
            }
        }

        // ------------------------------------------------------------------ HDRP
        static void SetupHDRP(Material m, Color baseColor, Texture2D baseTex, float metallic, float smoothness, Texture2D mask,
            Texture2D normal, float normalScale, Color emission, Texture2D emisTex, bool hasEmission, string blend, float cutoff, bool doubleSided)
        {
            SetC(m, "_BaseColor", baseColor);
            SetTex(m, "_BaseColorMap", baseTex);
            SetF(m, "_Metallic", metallic);
            SetF(m, "_Smoothness", smoothness);
            if (mask != null)
            {
                SetTex(m, "_MaskMap", mask);
                SetF(m, "_MetallicRemapMin", 0f); SetF(m, "_MetallicRemapMax", 1f);
                SetF(m, "_SmoothnessRemapMin", 0f); SetF(m, "_SmoothnessRemapMax", 1f);
                SetF(m, "_AORemapMin", 0f); SetF(m, "_AORemapMax", 1f);
            }
            if (normal != null)
            {
                SetTex(m, "_NormalMap", normal);
                SetF(m, "_NormalScale", normalScale);
            }
            if (hasEmission)
            {
                SetC(m, "_EmissiveColor", emission);
                SetC(m, "_EmissiveColorLDR", emission.maxColorComponent > 0 ? (emission / emission.maxColorComponent).gamma : Color.black);
                SetF(m, "_EmissiveIntensity", emission.maxColorComponent);
                SetTex(m, "_EmissiveColorMap", emisTex);
            }
            SetF(m, "_DoubleSidedEnable", doubleSided ? 1f : 0f);
            if (blend == "clip")
            {
                SetF(m, "_AlphaCutoffEnable", 1f);
                SetF(m, "_AlphaCutoff", cutoff);
            }
            else if (blend == "blend")
            {
                SetF(m, "_SurfaceType", 1f);
                SetF(m, "_BlendMode", 0f);
            }
            // Let HDRP set keywords/passes from the properties.
            var t = Type.GetType("UnityEditor.Rendering.HighDefinition.HDMaterial, Unity.RenderPipelines.HighDefinition.Editor");
            var validate = t?.GetMethod("ValidateMaterial", new[] { typeof(Material) });
            if (validate != null)
            {
                try { validate.Invoke(null, new object[] { m }); }
                catch (Exception e) { Debug.LogWarning("[Blend Scene Importer] HDMaterial.ValidateMaterial failed: " + e.Message); }
            }
        }

        // ------------------------------------------------------------------ Built-in Standard
        static void SetupStandard(Material m, Color baseColor, Texture2D baseTex, float metallic, float smoothness, Texture2D mask,
            Texture2D normal, float normalScale, Color emission, Texture2D emisTex, bool hasEmission, string blend, float cutoff)
        {
            SetC(m, "_Color", baseColor);
            SetTex(m, "_MainTex", baseTex);
            SetF(m, "_Metallic", metallic);
            SetF(m, "_Glossiness", smoothness);
            if (mask != null)
            {
                SetTex(m, "_MetallicGlossMap", mask);
                SetF(m, "_GlossMapScale", 1f);
                m.EnableKeyword("_METALLICGLOSSMAP");
            }
            if (normal != null)
            {
                SetTex(m, "_BumpMap", normal);
                SetF(m, "_BumpScale", normalScale);
                m.EnableKeyword("_NORMALMAP");
            }
            if (hasEmission)
            {
                SetC(m, "_EmissionColor", emission);
                SetTex(m, "_EmissionMap", emisTex);
                m.EnableKeyword("_EMISSION");
            }
            switch (blend)
            {
                case "clip":
                    SetF(m, "_Mode", 1f);
                    SetF(m, "_Cutoff", cutoff);
                    m.SetOverrideTag("RenderType", "TransparentCutout");
                    SetF(m, "_SrcBlend", (float)BlendMode.One);
                    SetF(m, "_DstBlend", (float)BlendMode.Zero);
                    SetF(m, "_ZWrite", 1f);
                    m.EnableKeyword("_ALPHATEST_ON");
                    m.renderQueue = (int)RenderQueue.AlphaTest;
                    break;
                case "blend":
                    SetF(m, "_Mode", 2f);
                    m.SetOverrideTag("RenderType", "Transparent");
                    SetF(m, "_SrcBlend", (float)BlendMode.SrcAlpha);
                    SetF(m, "_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                    SetF(m, "_ZWrite", 0f);
                    m.EnableKeyword("_ALPHABLEND_ON");
                    m.renderQueue = (int)RenderQueue.Transparent;
                    break;
            }
        }
    }

    /// <summary>Per-platform texture compression for textures embedded in the imported asset.</summary>
    public static class TextureCompression
    {
        public static void Compress(Texture2D tex, BuildTarget target, bool normal, bool alpha)
        {
            var fmt = Pick(target, normal, alpha);
            bool blockAligned = tex.width % 4 == 0 && tex.height % 4 == 0;
            bool astc = fmt.ToString().StartsWith("ASTC");
            if (!astc && !blockAligned) return; // BC/DXT need multiple-of-4 sizes; keep RGBA32
            try
            {
                EditorUtility.CompressTexture(tex, fmt, TextureCompressionQuality.Normal);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Blend Scene Importer] Could not compress '{tex.name}' to {fmt}: {e.Message}");
            }
        }

        static TextureFormat Pick(BuildTarget t, bool normal, bool alpha)
        {
            string name = t.ToString();
            bool mobile = t == BuildTarget.Android || t == BuildTarget.iOS || t == BuildTarget.tvOS || name.Contains("VisionOS");
            if (mobile) return normal ? TextureFormat.ASTC_4x4 : TextureFormat.ASTC_6x6;
            if (t == BuildTarget.WebGL) return alpha || normal ? TextureFormat.DXT5 : TextureFormat.DXT1;
            if (normal) return TextureFormat.BC5;
            return alpha ? TextureFormat.BC7 : TextureFormat.DXT1;
        }
    }
}
