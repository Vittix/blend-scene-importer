# Changelog

## [1.4.0] - 2026-12-01
- Importer **Hierarchy** tab: the Blender object tree with a checkbox per object (excluded objects and their children are skipped by Blender, so imports get faster), wildcard name patterns, Skip Empty Objects, live count, search.
- **Object Info Components** (None / Custom Properties / All). Default Custom Properties: BlendObjectInfo only where custom properties remain after the conventions (unity_tag, unity_layer, unity_static, unity_active, unity_collider) are applied. Replaces "Object Info On All".
- Unity → Blender export: **Skip Empty Objects** (default on) and editor-hidden objects (e.g. Unity-RecorderSessions) are never exported.
- Manifest: full object hierarchy and filter counts. Importer version 5 (re-imports .blend files once).

## [1.3.0] - 2026-12-01
- Materials tab: **Search and Remap** uses existing project materials (search folder or whole project). Matches the original Unity material by GUID for Unity-exported .blend files (`unity_material` custom property), otherwise by name (case-insensitive, Blender `.001` suffix ignored). Remaps are stored in the .meta.
- Fix: metallic/smoothness lost on Unity → Blender → Unity. The Blender reader now understands Math nodes (Multiply / Add / Subtract, e.g. `1 - x`, `x * k`) on Metallic/Roughness: plain scales are kept as material values (RetroUberShader `_Metalnes`/`_Smoothnes`), other transforms are baked into the mask. Before, the smoothness channel of the mask came out flat (all 0 or all 1).
- Fix: profiled shaders (e.g. RetroUberShader) no longer force metallic/smoothness values to 1 when a mask is present; URP Lit now uses the smoothness scale with a mask.
- Mask textures keep point filtering / clamp from the source textures.

## [1.2.0] - 2026-12-01
- Custom shader profiles (Project Settings), with presets for RetroUberShader / Pulsing / Character: used by the importer to create materials and by the exporter to read them (channel-aware metallic/smoothness maps, value x map, black-default maps, HDR emission + intensity, alpha clip, cull).
- Shader choice per material (Blender custom property 'unity_shader'), per file (importer) or per project.
- Pass-through of shader properties as Blender material custom properties (both directions), e.g. _Color_Bits, _SnapVertex.
- Export: Skinned Meshes option (Skip by default, with bones and rig-only hierarchies; Bind Pose; Current Pose).
- Warning for the '_AlphaClip' name clash with URP's Alpha Clipping toggle.

## [1.1.0] - 2026-12-01
- New: Unity -> Blender (.blend) and FBX export (Tools > Blend Scene > Export to Blender or FBX…).
- Exact inverse axis conversion of the importer (lossless Blender -> Unity -> Blender round trip, verified in world space).
- Instancing preserved: shared meshes as linked duplicates, prefab/model instances as Collection Instances (nested), GPU instance groups as linked duplicates or Geometry Nodes instances with exact matrices; FBX keeps shared meshes.
- Materials (URP/HDRP/Standard/vertex color) to Principled BSDF, GPU read-back for compressed/non-readable textures, normal map reconstruction, inverse light units, cameras, custom properties.
- Optional quad rebuild that preserves custom normals.

## [1.0.1] - 2026-11-25
- URP: vertex color shader rebuilt on URP 17 (Unity 6) LitForwardPass: APV, new lightmaps, Forward+/cluster light loop, foveated rendering, motion vectors (incl. XR). Fixes `_Surface` removed from LitInput in URP 17.6.
- URP: material keywords/render state set through URP's own BaseShaderGUI/LitGUI.SetMaterialKeywords.

## [1.0.0] - 2026-11-25
- First release: ScriptedImporter for .blend (Blender 4.3+, target 5.3).
- Evaluated meshes (modifiers, Geometry Nodes), named attributes to UV channels, MikkTSpace tangents.
- Instances (GN, collection, particles, verts/faces) as GameObjects or GPU instancing.
- Lights with pipeline-aware unit conversion, physical cameras, splines (BlendSplineData + Unity Splines).
- Principled BSDF to URP/HDRP/Built-in Lit, packed mask maps, per-platform texture compression, material remapping/extraction.
- Bundled "BlendScene/Lit Vertex Color" shader (URP + Built-in) for Base Color x Color Attribute materials.
- Geometry Nodes modifier inputs editable from the importer inspector (incl. menu inputs).
- Custom property conventions and IBlendScenePostprocessor extension point.
