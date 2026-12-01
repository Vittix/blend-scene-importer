using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace BlendScene.Editor
{
    public enum TexChannel { R, G, B, A }

    /// <summary>
    /// Describes how a custom shader (e.g. a Shader Graph) maps to the Blender Principled BSDF.
    /// Used by the importer to create materials with this shader, and by the exporter to read them back.
    /// Leave a property name empty when the shader has no such input.
    /// </summary>
    [Serializable]
    public sealed class ShaderProfile
    {
        [Tooltip("Shader name as shown in the material's Shader menu, e.g. 'Shader Graphs/RetroUberShader'.")]
        public string shaderName = "";
        [Tooltip("Optional direct reference (wins over the name).")]
        public Shader shader;

        [Header("Base")]
        public string baseMap = "_BaseMap";
        public string baseColor = "_BaseColor";

        [Header("Metallic / Smoothness")]
        public string metallicMap = "";
        public TexChannel metallicChannel = TexChannel.R;
        public string smoothnessMap = "";
        public TexChannel smoothnessChannel = TexChannel.A;
        public string metallic = "_Metallic";
        public string smoothness = "_Smoothness";
        [Tooltip("The shader multiplies the map by the value (map x value). Off: the map replaces the value (URP Lit style).")]
        public bool valuesMultiplyMaps = true;
        [Tooltip("The metallic/smoothness maps default to black: without a texture the value has no effect, so a white texture is assigned.")]
        public bool mapsDefaultBlack = false;

        [Header("Normal")]
        public string normalMap = "_BumpMap";
        public string normalScale = "_BumpScale";

        [Header("Emission")]
        public string emissionMap = "";
        public string emissionColor = "";
        [Tooltip("Separate intensity multiplier (color is then stored normalized).")]
        public string emissionIntensity = "";

        [Header("Alpha / Faces")]
        public string alphaCutoff = "_Cutoff";
        [Tooltip("The shader always alpha-clips (Shader Graph target with Alpha Clipping on).")]
        public bool alwaysAlphaClip = false;
        public string cull = "_Cull";

        [Header("Misc")]
        [Tooltip("The shader multiplies Base Color by the mesh vertex color.")]
        public bool supportsVertexColor = false;
        [Tooltip("The shader samples textures with a Point sampler: exported Blender images use 'Closest'.")]
        public bool pointSampling = false;
        [Tooltip("Other float/vector/color properties are copied to and from Blender material custom properties with the same name (e.g. _Color_Bits).")]
        public bool passThroughOtherProperties = true;

        public string DisplayName => string.IsNullOrEmpty(shaderName) ? (shader != null ? shader.name : "(unnamed)") : shaderName;

        public Shader Resolve() => shader != null ? shader : (string.IsNullOrEmpty(shaderName) ? null : Shader.Find(shaderName));

        public bool Matches(Shader s) => s != null && (s == shader || s.name == shaderName);

        /// <summary>Property names consumed by the semantic mapping (not passed through).</summary>
        public HashSet<string> MappedProperties() => new HashSet<string>(new[]
        {
            baseMap, baseColor, metallicMap, smoothnessMap, metallic, smoothness, normalMap, normalScale,
            emissionMap, emissionColor, emissionIntensity, alphaCutoff,
        }.Where(p => !string.IsNullOrEmpty(p)));

        // ---------------------------------------------------------------- presets
        public static ShaderProfile RetroUber() => new ShaderProfile
        {
            shaderName = "Shader Graphs/RetroUberShader",
            baseMap = "_BaseMap", baseColor = "_BaseColor",
            metallicMap = "_MetalTexture", metallicChannel = TexChannel.R,
            smoothnessMap = "_MetalTexture", smoothnessChannel = TexChannel.A,
            metallic = "_Metalnes", smoothness = "_Smoothnes", valuesMultiplyMaps = true, mapsDefaultBlack = false,
            normalMap = "_NormalMap", normalScale = "_NormalStrength",
            emissionMap = "_EmissiveTexture", emissionColor = "_EmissiveColor", emissionIntensity = "_EmissiveIntensity",
            alphaCutoff = "_AlphaClip", alwaysAlphaClip = true, cull = "_Cull",
            supportsVertexColor = false, pointSampling = true, passThroughOtherProperties = true,
        };

        public static ShaderProfile RetroUberPulsing()
        {
            var p = RetroUber();
            p.shaderName = "Shader Graphs/RetroUberShaderPulsing";
            p.emissionMap = p.emissionColor = p.emissionIntensity = ""; // emission is procedural
            return p;
        }

        public static ShaderProfile RetroUberCharacter()
        {
            var p = RetroUber();
            p.shaderName = "Shader Graphs/RetroUberShaderCharacter";
            p.metallicMap = "_MetalnesTexture";
            p.metallicChannel = TexChannel.R;
            p.smoothnessMap = "_SmoothnesTexture";
            p.smoothnessChannel = TexChannel.R;
            p.metallic = "_MetalInt";
            p.smoothness = "_SmoothInt";
            p.mapsDefaultBlack = true;
            p.emissionMap = "_EmissionText";
            p.emissionColor = p.emissionIntensity = "";
            return p;
        }

        public static List<ShaderProfile> DefaultPresets() => new List<ShaderProfile> { RetroUber(), RetroUberPulsing(), RetroUberCharacter() };
    }

    public static class ShaderProfiles
    {
        public const string PipelineLit = "(Pipeline Lit)";

        public static List<ShaderProfile> All => BlendSceneProjectSettings.instance.shaderProfiles;

        public static ShaderProfile Find(string shaderName) =>
            string.IsNullOrEmpty(shaderName) ? null : All.FirstOrDefault(p => p != null && p.DisplayName == shaderName);

        public static ShaderProfile ForShader(Shader s) => s == null ? null : All.FirstOrDefault(p => p != null && p.Matches(s));

        public static string[] Names() => new[] { PipelineLit }.Concat(All.Where(p => p != null).Select(p => p.DisplayName)).ToArray();
    }
}
