# SPDX-License-Identifier: MIT
"""
Blend Scene Importer - Unity -> Blender builder.

Reads the exchange folder written by the Unity exporter (manifest.json + data.bin + textures/)
and builds a Blender scene, then saves a .blend and/or exports an FBX.

Everything in the manifest is in Unity space (Y-up, left-handed). This script applies the exact
inverse of the import conversion, so Blender -> Unity -> Blender round-trips are lossless:
    p_blender = C^T p_unity,  (x, y, z) -> (-x, -z, y)

Instancing is preserved:
  - meshes shared by several Unity renderers  -> one Blender mesh, linked duplicates
  - prefab / model instances without overrides -> Collection Instances (prefab = collection)
  - GPU-instanced groups (BlendInstancedRenderer) -> linked duplicates, or a Geometry Nodes
    "Instance on Points" setup with exact per-instance matrices above a threshold

Usage:
    blender -b --factory-startup --python blendscene_unity_to_blend.py -- --in DIR [--blend OUT.blend]
        [--fbx OUT.fbx] [--fbx-preset unity|dcc] [--options OPTIONS.json]
"""

import bpy
import sys
import os
import json
import math
import argparse
import traceback

import numpy as np
from mathutils import Matrix

FORMAT_VERSION = 1
BUILDER_VERSION = "1.1.0"

C4 = np.array([[-1, 0, 0, 0], [0, 0, 1, 0], [0, -1, 0, 0], [0, 0, 0, 1]], dtype=np.float64)
CT4 = C4.T.copy()
F4 = np.diag([1.0, 1.0, -1.0, 1.0])

DEFAULT_OPTIONS = {
    "gnInstanceThreshold": 500,     # instance groups with at least this many copies use Geometry Nodes
    "joinTrianglesToQuads": False,  # rebuild quads from triangle pairs (nicer for editing)
    "packTextures": True,           # pack images inside the .blend
    "punctualLightScale": 1.0,
    "sunLightScale": 1.0,
    "areaLightScale": 1.0,
    "sceneName": "",
}


def unity_to_blender_world(m_u, forward_basis=False):
    """World matrix Unity -> Blender (inverse of the importer)."""
    return CT4 @ m_u @ (F4 if forward_basis else C4)


def conv_points(a):
    """(n,3) Unity -> Blender: (x,y,z) -> (-x,-z,y)."""
    a = np.asarray(a, dtype=np.float32).reshape(-1, 3)
    out = np.empty_like(a)
    out[:, 0] = -a[:, 0]
    out[:, 1] = -a[:, 2]
    out[:, 2] = a[:, 1]
    return out


def trs_matrix(t, r, s):
    x, y, z, w = r
    # rotation matrix from quaternion (same formula in Unity and mathutils)
    rot = np.array([
        [1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)],
        [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
        [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)],
    ])
    m = np.eye(4)
    m[:3, :3] = rot @ np.diag(s)
    m[:3, 3] = t
    return m


def to_matrix(m):
    return Matrix(m.tolist())


class Builder:
    def __init__(self, in_dir, opts):
        self.dir = in_dir
        self.opt = dict(DEFAULT_OPTIONS)
        self.opt.update(opts or {})
        with open(os.path.join(in_dir, "manifest.json"), "r", encoding="utf-8") as f:
            self.m = json.load(f)
        with open(os.path.join(in_dir, "data.bin"), "rb") as f:
            self.bin = f.read()
        self.meshes = {}
        self.materials = {}
        self.images = {}
        self.warnings = []
        self.stats = {"objects": 0, "meshes": 0, "linkedDuplicates": 0, "collectionInstances": 0, "gnInstances": 0}

    def warn(self, msg):
        if msg not in self.warnings:
            self.warnings.append(msg)
            print("[BlendScene] WARNING:", msg)

    def buf(self, ref, dtype, comp=1):
        off, length = ref
        a = np.frombuffer(self.bin, dtype=dtype, count=length // np.dtype(dtype).itemsize, offset=off)
        return a.reshape(-1, comp) if comp > 1 else a

    # ------------------------------------------------------------------ scene
    def run(self):
        if self.m.get("format") != FORMAT_VERSION:
            self.warn("Unknown manifest format %s" % self.m.get("format"))
        bpy.ops.wm.read_factory_settings(use_empty=True)
        scene = bpy.context.scene
        scene.name = self.opt["sceneName"] or self.m.get("scene", "Unity")
        scene.unit_settings.system = "METRIC"
        scene.unit_settings.scale_length = 1.0
        self.scene = scene

        # prefabs -> collections, kept out of the view layer and instanced by empties
        self.collections = []
        lib = None
        if self.m.get("collections"):
            lib = bpy.data.collections.new("_UnityPrefabs")
            scene.collection.children.link(lib)
        for c in self.m.get("collections", []):
            coll = bpy.data.collections.new(c["name"])
            lib.children.link(coll)
            self.collections.append(coll)
        for c, coll in zip(self.m.get("collections", []), self.collections):
            self.build_nodes(c["nodes"], coll)
        if lib is not None:
            lc = bpy.context.view_layer.layer_collection.children.get(lib.name)
            if lc is not None:
                lc.exclude = True

        root = bpy.data.collections.new(self.m.get("rootName", "Unity Export"))
        scene.collection.children.link(root)
        self.build_nodes(self.m["nodes"], root)

        cams = [o for o in root.all_objects if o.type == "CAMERA"]
        if cams:
            scene.camera = next((o for o in cams if o.get("unity_main_camera")), cams[0])
        bpy.context.view_layer.update()

    def build_nodes(self, nodes, coll):
        objs = []
        world = []
        for n in nodes:
            m_local = trs_matrix(n["t"], n["r"], n["s"])
            w = world[n["parent"]] @ m_local if n["parent"] >= 0 else m_local
            world.append(w)
        for i, n in enumerate(nodes):
            ob = self.build_node(n, world[i], coll)
            objs.append(ob)
        for i, n in enumerate(nodes):
            if n["parent"] >= 0 and objs[i] is not None and objs[n["parent"]] is not None:
                mw = objs[i].matrix_world.copy()
                objs[i].parent = objs[n["parent"]]
                objs[i].matrix_world = mw
        return objs

    def build_node(self, n, w_u, coll):
        name = n.get("name", "Object")
        data = None
        forward = False
        kind = "EMPTY"
        if "light" in n:
            data = self.make_light(self.m["lights"][n["light"]], name)
            forward = True
            kind = "LIGHT"
        elif "camera" in n:
            data = self.make_camera(self.m["cameras"][n["camera"]], name)
            forward = True
            kind = "CAMERA"
        elif "mesh" in n:
            data = self.get_mesh(n["mesh"], n.get("materials", []))
            kind = "MESH"
        ob = bpy.data.objects.new(name, data)
        coll.objects.link(ob)
        self.stats["objects"] += 1
        ob.matrix_world = to_matrix(unity_to_blender_world(w_u, forward))
        if kind == "MESH":
            self.assign_materials(ob, n.get("materials", []))
        if "collection" in n:
            ob.instance_type = "COLLECTION"
            ob.instance_collection = self.collections[n["collection"]]
            ob.empty_display_size = 0.25
            self.stats["collectionInstances"] += 1
        if not n.get("active", True):
            ob.hide_viewport = False
            ob.hide_set(True)
            ob.hide_render = True
        for k, v in (n.get("props") or {}).items():
            try:
                ob[k] = v
            except Exception:
                ob[k] = json.dumps(v)
        if n.get("mainCamera"):
            ob["unity_main_camera"] = 1
        for g in n.get("instances", []):
            self.build_instances(ob, g, coll)
        return ob

    # ------------------------------------------------------------------ meshes
    def get_mesh(self, mi, mats):
        if mi in self.meshes:
            self.stats["linkedDuplicates"] += 1
            return self.meshes[mi]
        md = self.m["meshes"][mi]
        me = self.build_mesh(md)
        self.meshes[mi] = me
        self.stats["meshes"] += 1
        return me

    def build_mesh(self, md):
        st = md["streams"]
        pos_u = self.buf(st["position"]["data"], np.float32, 3)
        nv = len(pos_u)
        pos = conv_points(pos_u)
        # weld vertices that Unity split for seams (same position) so Blender topology is connected
        uniq, inv = np.unique(pos, axis=0, return_inverse=True)
        inv = inv.ravel()
        ifmt = np.uint32 if md.get("indexFormat", 32) == 32 else np.uint16
        all_idx = self.buf(md["indices"], ifmt).astype(np.int64)
        tris, mat_idx = [], []
        for si, sm in enumerate(md["submeshes"]):
            t = all_idx[sm["start"]: sm["start"] + sm["count"]].reshape(-1, 3)
            tris.append(t)
            mat_idx.append(np.full(len(t), si, np.int32))
        tris = np.concatenate(tris) if tris else np.zeros((0, 3), np.int64)
        mat_idx = np.concatenate(mat_idx) if mat_idx else np.zeros(0, np.int32)
        tris = tris[:, [0, 2, 1]]  # Unity clockwise -> Blender counter-clockwise
        corners = tris.ravel()                     # unity vertex index per corner
        nt = len(tris)

        me = bpy.data.meshes.new(md.get("name", "Mesh"))
        me.vertices.add(len(uniq))
        me.vertices.foreach_set("co", uniq.astype(np.float32).ravel())
        me.loops.add(nt * 3)
        me.loops.foreach_set("vertex_index", inv[corners].astype(np.int32))
        me.polygons.add(nt)
        me.polygons.foreach_set("loop_start", np.arange(0, nt * 3, 3, dtype=np.int32))
        me.polygons.foreach_set("material_index", mat_idx)

        for ch in range(8):
            s = st.get("uv%d" % ch)
            if s is None:
                continue
            comp = s.get("components", 2)
            uv = self.buf(s["data"], np.float32, comp)[:, :2]
            names = md.get("uvNames") or []
            layer = me.uv_layers.new(name=names[ch] if ch < len(names) and names[ch] else ("UVMap" if ch == 0 else "UVMap%d" % ch))
            layer.uv.foreach_set("vector", uv[corners].astype(np.float32).ravel())
        if "color" in st:
            col = self.buf(st["color"]["data"], np.float32, 4)
            ca = me.color_attributes.new(st["color"].get("name", "Col"), "FLOAT_COLOR", "CORNER")
            ca.data.foreach_set("color", col[corners].astype(np.float32).ravel())
            me.color_attributes.render_color_index = 0
            me.color_attributes.active_color_index = 0

        me.update(calc_edges=True)
        me.validate(clean_customdata=False)
        nrm = None
        if "normal" in st and len(me.loops) == nt * 3:
            nrm = conv_points(self.buf(st["normal"]["data"], np.float32, 3))
            nrm = nrm / np.maximum(np.linalg.norm(nrm, axis=1, keepdims=True), 1e-12)
            nrm = nrm[corners]  # per original corner
        if self.opt["joinTrianglesToQuads"] and nt > 1:
            import bmesh
            bm = bmesh.new()
            bm.from_mesh(me)
            bmesh.ops.join_triangles(bm, faces=bm.faces, angle_face_threshold=math.radians(40),
                                     angle_shape_threshold=math.radians(40), cmp_uvs=True, cmp_vcols=True, cmp_materials=True)
            bm.to_mesh(me)
            bm.free()
        if nrm is not None:
            try:
                if len(me.loops) == nt * 3:
                    me.normals_split_custom_set(nrm.tolist())
                else:
                    # faces were merged: each corner takes the normal it had in its original triangle
                    tri_v = inv[corners].reshape(-1, 3)
                    lookup = {}
                    for t in range(nt):
                        tv = frozenset(tri_v[t].tolist())
                        for k in range(3):
                            lookup.setdefault(int(tri_v[t, k]), []).append((tv, t * 3 + k))
                    loop_v = np.empty(len(me.loops), np.int32)
                    me.loops.foreach_get("vertex_index", loop_v)
                    out = np.zeros((len(me.loops), 3), np.float32)
                    for poly in me.polygons:
                        fv = set(poly.vertices)
                        for li in range(poly.loop_start, poly.loop_start + poly.loop_total):
                            cands = lookup.get(int(loop_v[li]), [])
                            src = next((c for tv, c in cands if tv <= fv), cands[0][1] if cands else None)
                            if src is not None:
                                out[li] = nrm[src]
                    me.normals_split_custom_set(out.tolist())
            except Exception as e:
                self.warn("Mesh '%s': custom normals not set (%s)" % (me.name, e))
        return me

    # ------------------------------------------------------------------ instances
    def build_instances(self, owner, g, coll):
        mats = self.buf(g["matrices"], np.float32, 16).reshape(-1, 4, 4).astype(np.float64)  # row-major, Unity local
        count = len(mats)
        if g.get("kind") == "light":
            light = self.m["lights"][g["light"]]
            for i, m in enumerate(mats):
                ob = bpy.data.objects.new("%s_%d" % (light.get("name", "Light"), i), self.make_light(light, light.get("name", "Light")))
                coll.objects.link(ob)
                ob.parent = owner
                ob.matrix_parent_inverse.identity()
                ob.matrix_basis = to_matrix(CT4 @ m @ F4)
            return
        me = self.get_mesh(g["mesh"], g.get("materials", []))
        local_b = np.einsum("ij,njk,kl->nil", CT4, mats, C4)  # instance matrices in the owner's Blender space
        if count >= self.opt["gnInstanceThreshold"]:
            self.build_gn_instances(owner, me, g.get("materials", []), local_b, coll)
            return
        for i in range(count):
            ob = bpy.data.objects.new("%s_%d" % (me.name, i), me)
            coll.objects.link(ob)
            self.assign_materials(ob, g.get("materials", []))
            ob.parent = owner
            ob.matrix_parent_inverse.identity()
            ob.matrix_basis = to_matrix(local_b[i])
            self.stats["linkedDuplicates"] += 1
            self.stats["objects"] += 1

    def build_gn_instances(self, owner, me, mat_idx, local_b, coll):
        # source object (hidden) holding the mesh
        src = bpy.data.objects.new(me.name + "_InstanceSource", me)
        coll.objects.link(src)
        self.assign_materials(src, mat_idx)
        src.hide_set(True)
        src.hide_render = True
        src.parent = owner
        src.matrix_parent_inverse.identity()
        # point cloud mesh with one point per instance and its full matrix as FLOAT4X4 attribute
        n = len(local_b)
        pts = bpy.data.meshes.new(me.name + "_InstancePoints")
        pts.vertices.add(n)
        pts.vertices.foreach_set("co", local_b[:, :3, 3].astype(np.float32).ravel())
        attr = pts.attributes.new("unity_instance_matrix", "FLOAT4X4", "POINT")
        attr.data.foreach_set("value", local_b.transpose(0, 2, 1).astype(np.float32).ravel())  # column-major
        holder = bpy.data.objects.new(me.name + " Instances", pts)
        coll.objects.link(holder)
        holder.parent = owner
        holder.matrix_parent_inverse.identity()

        ng = bpy.data.node_groups.get("UnityInstances")
        if ng is None:
            ng = bpy.data.node_groups.new("UnityInstances", "GeometryNodeTree")
            ng.interface.new_socket("Geometry", in_out="INPUT", socket_type="NodeSocketGeometry")
            ng.interface.new_socket("Instance", in_out="INPUT", socket_type="NodeSocketObject")
            ng.interface.new_socket("Geometry", in_out="OUTPUT", socket_type="NodeSocketGeometry")
            N, L = ng.nodes, ng.links
            gi = N.new("NodeGroupInput")
            go = N.new("NodeGroupOutput")
            m2p = N.new("GeometryNodeMeshToPoints")
            oi = N.new("GeometryNodeObjectInfo")
            oi.inputs["As Instance"].default_value = True
            iop = N.new("GeometryNodeInstanceOnPoints")
            na = N.new("GeometryNodeInputNamedAttribute")
            na.data_type = "FLOAT4X4"
            na.inputs["Name"].default_value = "unity_instance_matrix"
            sit = N.new("GeometryNodeSetInstanceTransform")
            L.new(gi.outputs["Geometry"], m2p.inputs["Mesh"])
            L.new(gi.outputs["Instance"], oi.inputs["Object"])
            L.new(m2p.outputs["Points"], iop.inputs["Points"])
            L.new(oi.outputs["Geometry"], iop.inputs["Instance"])
            L.new(iop.outputs["Instances"], sit.inputs["Instances"])
            L.new(na.outputs["Attribute"], sit.inputs["Transform"])
            L.new(sit.outputs["Instances"], go.inputs["Geometry"])
            # Object Info adds the source's own transform; cancel it by using its relative space
            oi.transform_space = "ORIGINAL"
        mod = holder.modifiers.new("Unity Instances", "NODES")
        mod.node_group = ng
        ident = next(i.identifier for i in ng.interface.items_tree if getattr(i, "in_out", "") == "INPUT" and i.socket_type == "NodeSocketObject")
        s = getattr(getattr(mod, "properties", None), "inputs", None)
        if s is not None and hasattr(s, ident):
            getattr(s, ident).value = src
        else:
            mod[ident] = src
        self.stats["gnInstances"] += n

    # ------------------------------------------------------------------ materials
    def assign_materials(self, ob, mat_idx):
        me = ob.data
        mats = [self.get_material(i) for i in mat_idx]
        if not me.materials:
            for m in mats:
                me.materials.append(m)
            return
        # mesh already has materials (shared mesh): use object-level slots when they differ
        if [m for m in me.materials] != mats:
            for i, m in enumerate(mats[: len(ob.material_slots)]):
                ob.material_slots[i].link = "OBJECT"
                ob.material_slots[i].material = m

    def get_image(self, ti, non_color):
        key = (ti, non_color)
        if key in self.images:
            return self.images[key]
        t = self.m["textures"][ti]
        path = os.path.join(self.dir, t["file"])
        img = bpy.data.images.load(path, check_existing=False)
        img.name = t.get("name", os.path.basename(path))
        if non_color:
            img.colorspace_settings.name = "Non-Color"
            img.alpha_mode = "CHANNEL_PACKED"
        if self.opt["packTextures"]:
            img.pack()
        self.images[key] = img
        return img

    def get_material(self, mi):
        if mi is None or mi < 0:
            return None
        if mi in self.materials:
            return self.materials[mi]
        md = self.m["materials"][mi]
        try:
            mat = self.build_material(md)
        except Exception as e:
            traceback.print_exc()
            self.warn("Material '%s' failed: %s" % (md.get("name"), e))
            mat = bpy.data.materials.new(md.get("name", "Material"))
        self.materials[mi] = mat
        return mat

    def build_material(self, md):
        mat = bpy.data.materials.new(md.get("name", "Material"))
        if mat.node_tree is None:  # Blender < 5: node trees are opt-in (use_nodes is removed in 6.0)
            mat.use_nodes = True
        nt = mat.node_tree
        N, L = nt.nodes, nt.links
        bsdf = N.get("Principled BSDF") or N.new("ShaderNodeBsdfPrincipled")
        out = N.get("Material Output")
        bsdf.location = (0, 0)
        x = -700

        def image_node(ti, non_color, y, label):
            node = N.new("ShaderNodeTexImage")
            node.image = self.get_image(ti, non_color)
            node.location = (x, y)
            node.label = label
            t = self.m["textures"][ti]
            node.interpolation = "Closest" if t.get("filter") == "point" else "Linear"
            node.extension = {"clamp": "EXTEND", "mirror": "MIRROR"}.get(t.get("wrap"), "REPEAT")
            st = md.get("tilingOffset")
            if st and (st[0] != 1 or st[1] != 1 or st[2] != 0 or st[3] != 0):
                tc = N.new("ShaderNodeTexCoord")
                tc.location = (x - 500, y)
                mp = N.new("ShaderNodeMapping")
                mp.location = (x - 300, y)
                mp.inputs["Scale"].default_value = (st[0], st[1], 1)
                mp.inputs["Location"].default_value = (st[2], st[3], 0)
                L.new(tc.outputs["UV"], mp.inputs["Vector"])
                L.new(mp.outputs["Vector"], node.inputs["Vector"])
            return node

        bc = md.get("baseColor", [0.8, 0.8, 0.8, 1])
        maps = md.get("maps", {})
        base_out = None
        alpha_out = None
        if "base" in maps:
            tex = image_node(maps["base"], False, 300, "Base Map")
            base_out = tex.outputs["Color"]
            alpha_out = tex.outputs["Alpha"]
            if any(abs(c - 1.0) > 1e-4 for c in bc[:3]):
                mul = N.new("ShaderNodeMix")
                mul.data_type = "RGBA"
                mul.blend_type = "MULTIPLY"
                mul.inputs["Factor"].default_value = 1.0
                mul.location = (-350, 350)
                L.new(base_out, mul.inputs["A"])
                mul.inputs["B"].default_value = (bc[0], bc[1], bc[2], 1)
                base_out = mul.outputs["Result"]
        if md.get("vertexColor"):
            vc = N.new("ShaderNodeVertexColor")
            vc.layer_name = md.get("vertexColorLayer", "Col")
            vc.location = (x, 550)
            if base_out is None:
                bsdf.inputs["Base Color"].default_value = (bc[0], bc[1], bc[2], 1)
                tint = N.new("ShaderNodeMix")
                tint.data_type = "RGBA"
                tint.blend_type = "MULTIPLY"
                tint.inputs["Factor"].default_value = 1.0
                tint.inputs["A"].default_value = (bc[0], bc[1], bc[2], 1)
                base_out = tint.outputs["Result"]
                L.new(vc.outputs["Color"], tint.inputs["B"])
            else:
                vm = N.new("ShaderNodeVectorMath")
                vm.operation = "MULTIPLY"
                vm.location = (-200, 450)
                L.new(base_out, vm.inputs[0])
                L.new(vc.outputs["Color"], vm.inputs[1])
                base_out = vm.outputs["Vector"]
        if base_out is not None:
            L.new(base_out, bsdf.inputs["Base Color"])
        else:
            bsdf.inputs["Base Color"].default_value = (bc[0], bc[1], bc[2], 1)

        bsdf.inputs["Metallic"].default_value = float(md.get("metallic", 0.0))
        bsdf.inputs["Roughness"].default_value = 1.0 - float(md.get("smoothness", 0.5))
        chan_out = {"R": "Red", "G": "Green", "B": "Blue"}

        def channel_socket(spec, y, label):
            """spec = {"texture": i, "channel": "R|G|B|A"} -> socket with that channel."""
            tex = image_node(spec["texture"], True, y, label)
            ch = spec.get("channel", "R")
            if ch == "A":
                return tex.outputs["Alpha"]
            sep = N.new("ShaderNodeSeparateColor")
            sep.location = (x + 300, y)
            L.new(tex.outputs["Color"], sep.inputs["Color"])
            return sep.outputs[chan_out.get(ch, "Red")]

        def scaled(sock, value, y):
            if not md.get("valuesMultiply", False) or abs(value - 1.0) < 1e-5:
                return sock
            m = N.new("ShaderNodeMath")
            m.operation = "MULTIPLY"
            m.location = (-450, y)
            m.inputs[1].default_value = value
            L.new(sock, m.inputs[0])
            return m.outputs["Value"]

        if "metallicMap" in md:
            sock = scaled(channel_socket(md["metallicMap"], 50, "Metallic Map"), float(md.get("metallic", 1.0)), 50)
            L.new(sock, bsdf.inputs["Metallic"])
        if "smoothnessMap" in md:
            sock = scaled(channel_socket(md["smoothnessMap"], -150, "Smoothness Map"), float(md.get("smoothness", 1.0)), -150)
            inv = N.new("ShaderNodeMath")
            inv.operation = "SUBTRACT"
            inv.inputs[0].default_value = 1.0
            inv.location = (-250, -150)
            L.new(sock, inv.inputs[1])
            L.new(inv.outputs["Value"], bsdf.inputs["Roughness"])
        if "mask" in maps:
            tex = image_node(maps["mask"], True, 0, "Metallic/Smoothness")
            sep = N.new("ShaderNodeSeparateColor")
            sep.location = (-400, 0)
            L.new(tex.outputs["Color"], sep.inputs["Color"])
            L.new(sep.outputs["Red"], bsdf.inputs["Metallic"])
            inv = N.new("ShaderNodeMath")
            inv.operation = "SUBTRACT"
            inv.inputs[0].default_value = 1.0
            inv.location = (-400, -150)
            src = tex.outputs["Alpha"]
            if md.get("smoothnessSource") == "albedo_alpha" and alpha_out is not None:
                src = alpha_out
            L.new(src, inv.inputs[1])
            L.new(inv.outputs["Value"], bsdf.inputs["Roughness"])
        elif md.get("smoothnessSource") == "albedo_alpha" and alpha_out is not None:
            inv = N.new("ShaderNodeMath")
            inv.operation = "SUBTRACT"
            inv.inputs[0].default_value = 1.0
            L.new(alpha_out, inv.inputs[1])
            L.new(inv.outputs["Value"], bsdf.inputs["Roughness"])

        if "normal" in maps:
            tex = image_node(maps["normal"], True, -350, "Normal Map")
            nm = N.new("ShaderNodeNormalMap")
            nm.location = (-300, -350)
            nm.inputs["Strength"].default_value = float(md.get("normalScale", 1.0))
            L.new(tex.outputs["Color"], nm.inputs["Color"])
            L.new(nm.outputs["Normal"], bsdf.inputs["Normal"])

        em = md.get("emission", [0, 0, 0])
        if "emission" in maps:
            tex = image_node(maps["emission"], False, -650, "Emission")
            L.new(tex.outputs["Color"], bsdf.inputs["Emission Color"])
            bsdf.inputs["Emission Strength"].default_value = max(em) if max(em) > 0 else 1.0
        elif max(em) > 0:
            s = max(em)
            bsdf.inputs["Emission Color"].default_value = (em[0] / s, em[1] / s, em[2] / s, 1)
            bsdf.inputs["Emission Strength"].default_value = s

        blend = md.get("blend", "opaque")
        if blend in ("clip", "blend"):
            if alpha_out is not None:
                L.new(alpha_out, bsdf.inputs["Alpha"])
            bsdf.inputs["Alpha"].default_value = bc[3] if len(bc) > 3 else 1.0
            mat.surface_render_method = "BLENDED" if blend == "blend" else "DITHERED"
            if hasattr(mat, "alpha_threshold"):
                mat.alpha_threshold = float(md.get("alphaCutoff", 0.5))
        mat.use_backface_culling = not md.get("doubleSided", False)
        mat.diffuse_color = (bc[0], bc[1], bc[2], 1)
        if md.get("notes"):
            mat["unity_notes"] = "; ".join(md["notes"])
        mat["unity_shader"] = md.get("shader", "")
        if md.get("asset"):
            mat["unity_material"] = md["asset"]  # GUID of the source .mat
        for k, v in (md.get("props") or {}).items():
            try:
                mat[k] = v
            except Exception:
                mat[k] = json.dumps(v)
        return mat

    # ------------------------------------------------------------------ lights / cameras
    def make_light(self, d, name):
        t = d.get("type", "Point")
        btype = {"Point": "POINT", "Spot": "SPOT", "Directional": "SUN", "Rectangle": "AREA", "Disc": "AREA"}.get(t, "POINT")
        li = bpy.data.lights.new(name, btype)
        li.color = d.get("color", [1, 1, 1])[:3]
        I = float(d.get("intensity", 1.0))
        unit = d.get("unit", "unitless")
        A = 1.0
        if btype == "AREA":
            size = d.get("areaSize", [1, 1])
            if t == "Disc":
                li.shape = "DISK"
                li.size = 2.0 * size[0]
                A = math.pi * size[0] * size[0]
            else:
                li.shape = "RECTANGLE"
                li.size, li.size_y = size[0], size[1]
                A = size[0] * size[1]
        if unit == "unitless":
            if btype == "SUN":
                p = I * math.pi / self.opt["sunLightScale"]
            elif btype == "AREA":
                p = I * math.pi * math.pi * max(A, 1e-6) / self.opt["areaLightScale"]
            else:
                p = I * 4 * math.pi * math.pi / self.opt["punctualLightScale"]
        else:  # physical (HDRP), 683 lm/W
            if unit == "candela":
                I = I * 4 * math.pi
            elif unit == "ev100":
                I = 2 ** (I - 3) * 4 * math.pi
            p = I / 683.0
        li.energy = p
        if btype == "SPOT":
            outer = float(d.get("spotAngle", 30))
            li.spot_size = math.radians(outer)
            li.spot_blend = max(0.0, min(1.0, 1.0 - float(d.get("innerSpotAngle", outer)) / outer)) if outer > 0 else 0.0
        if btype in ("POINT", "SPOT") and d.get("range", 0) > 0:
            li.use_custom_distance = True
            li.cutoff_distance = float(d["range"])
        li.use_shadow = bool(d.get("shadows", True))
        return li

    def make_camera(self, d, name):
        cam = bpy.data.cameras.new(name)
        cam.clip_start = float(d.get("near", 0.1))
        cam.clip_end = float(d.get("far", 1000))
        aspect = float(d.get("aspect", 16 / 9))
        r = self.scene.render
        r.resolution_x, r.resolution_y = (1920, int(round(1920 / aspect))) if aspect >= 1 else (int(round(1080 * aspect)), 1080)
        if d.get("orthographic"):
            cam.type = "ORTHO"
            cam.sensor_fit = "VERTICAL"
            cam.ortho_scale = 2.0 * float(d.get("orthoSize", 5))
        else:
            cam.type = "PERSP"
            if d.get("physical"):
                sw, sh = d.get("sensor", [36, 24])
                cam.lens = float(d.get("focalLength", 50))
                fit = d.get("gateFit", "Horizontal")
                if fit == "Vertical":
                    cam.sensor_fit = "VERTICAL"
                    cam.sensor_height = sh
                    cam.sensor_width = sw
                else:
                    cam.sensor_fit = "HORIZONTAL"
                    cam.sensor_width = sw
                    cam.sensor_height = sh
                shift = d.get("lensShift", [0, 0])
                big = max(sw, sh)
                cam.shift_x = shift[0] * sw / big
                cam.shift_y = shift[1] * sh / big
            else:
                cam.sensor_fit = "VERTICAL"
                cam.sensor_height = 24.0
                cam.sensor_width = 24.0 * aspect
                cam.lens = 12.0 / math.tan(math.radians(float(d.get("fieldOfView", 60))) / 2.0)
        return cam

    # ------------------------------------------------------------------ output
    def save_blend(self, path):
        os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
        bpy.ops.wm.save_as_mainfile(filepath=path, compress=True, relative_remap=True)

    def realize_gn_instances_as_linked_duplicates(self):
        """FBX cannot store Geometry Nodes instances: turn them into objects sharing one mesh (FBX instancing)."""
        for holder in [o for o in bpy.data.objects if o.modifiers.get("Unity Instances")]:
            mod = holder.modifiers["Unity Instances"]
            ident = next(i.identifier for i in mod.node_group.interface.items_tree
                         if getattr(i, "in_out", "") == "INPUT" and i.socket_type == "NodeSocketObject")
            s = getattr(getattr(mod, "properties", None), "inputs", None)
            src = getattr(s, ident).value if s is not None and hasattr(s, ident) else mod[ident]
            attr = holder.data.attributes.get("unity_instance_matrix")
            if src is None or attr is None:
                continue
            n = len(holder.data.vertices)
            mats = np.empty(n * 16, np.float32)
            attr.data.foreach_get("value", mats)
            mats = mats.reshape(n, 4, 4).transpose(0, 2, 1)
            coll = holder.users_collection[0]
            parent = holder.parent
            base = np.array(holder.matrix_parent_inverse) if parent else np.eye(4)
            for i in range(n):
                ob = bpy.data.objects.new("%s_%d" % (src.data.name, i), src.data)
                coll.objects.link(ob)
                for si, slot in enumerate(src.material_slots):
                    if slot.link == "OBJECT":
                        ob.material_slots[si].link = "OBJECT"
                        ob.material_slots[si].material = slot.material
                ob.parent = parent
                ob.matrix_parent_inverse.identity()
                ob.matrix_basis = Matrix((base @ np.array(holder.matrix_basis) @ mats[i].astype(np.float64)).tolist())
            bpy.data.objects.remove(holder)
            bpy.data.objects.remove(src)

    def export_fbx(self, path, preset):
        os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
        self.realize_gn_instances_as_linked_duplicates()
        bpy.context.view_layer.update()
        unity = preset == "unity"
        bpy.ops.export_scene.fbx(
            filepath=path,
            use_selection=False,
            use_visible=False,
            apply_unit_scale=True,
            apply_scale_options="FBX_SCALE_ALL" if unity else "FBX_SCALE_NONE",
            axis_forward="-Z",
            axis_up="Y",
            bake_space_transform=unity,       # axes baked into geometry: no -90 deg rotations in Unity
            object_types={"EMPTY", "CAMERA", "LIGHT", "MESH", "OTHER"},
            use_mesh_modifiers=True,
            mesh_smooth_type="OFF",
            use_tspace=False,
            use_custom_props=True,
            colors_type="LINEAR",
            path_mode="COPY",
            embed_textures=True,
            bake_anim=False,
            add_leaf_bones=False,
        )


def parse_args(argv):
    argv = argv[argv.index("--") + 1:] if "--" in argv else []
    ap = argparse.ArgumentParser(prog="blendscene_unity_to_blend")
    ap.add_argument("--in", dest="indir", required=True)
    ap.add_argument("--blend", default="")
    ap.add_argument("--fbx", default="")
    ap.add_argument("--fbx-preset", default="unity", choices=["unity", "dcc"])
    ap.add_argument("--options", default="")
    return ap.parse_args(argv)


def main(argv=None):
    args = parse_args(sys.argv if argv is None else argv)
    status_path = os.path.join(args.indir, "status.json")
    try:
        opts = {}
        if args.options and os.path.isfile(args.options):
            with open(args.options, "r", encoding="utf-8-sig") as f:
                opts = json.load(f)
        b = Builder(args.indir, opts)
        b.run()
        if args.blend:
            b.save_blend(args.blend)
        if args.fbx:
            b.export_fbx(args.fbx, args.fbx_preset)
        with open(status_path, "w") as f:
            json.dump({"ok": True, "warnings": b.warnings, "stats": b.stats}, f)
        print("[BlendScene] built", b.stats)
    except Exception as e:
        tb = traceback.format_exc()
        print(tb)
        with open(status_path, "w") as f:
            json.dump({"ok": False, "error": str(e), "traceback": tb}, f)
        raise


if __name__ == "__main__":
    main()
