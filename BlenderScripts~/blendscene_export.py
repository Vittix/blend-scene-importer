# SPDX-License-Identifier: MIT
"""
Blend Scene Importer - Blender side exporter.

Runs inside Blender (headless) and writes an evaluated, Unity-ready description
of a scene:

    <out>/manifest.json   scene description (nodes, meshes, materials, lights ...)
    <out>/data.bin        binary buffers referenced from the manifest as [offset, length]
    <out>/textures/*      PNG / JPG images referenced by materials

Everything geometric is already converted to Unity space (Y-up, left-handed,
+Z forward) so the Unity side only copies data.

Usage (called by the Unity importer):
    blender -b --factory-startup -Y file.blend --python-exit-code 1 \
        --python blendscene_export.py -- --out DIR [--options FILE.json] [--overrides FILE.json]

Requires Blender 4.3+ (GeometrySet Python API). Target: Blender 5.3.
"""

import bpy
import sys
import os
import fnmatch
import json
import math
import zlib
import struct
import shutil
import argparse
import traceback

import numpy as np
from mathutils import Matrix

FORMAT_VERSION = 1
EXPORTER_VERSION = "1.0.0"

# ---------------------------------------------------------------------------
# Coordinate conversion
#
# Blender: right-handed, Z up, -Y is "front".  Unity: left-handed, Y up, +Z forward.
# p_unity = C @ p_blender  with  (x, y, z) -> (-x, z, -y)   (det = -1, flips handedness)
# This matches the glTF route (Blender -> glTF -> Unity) so assets face the same way.
#
# Every node gets a basis B so that   world_unity = C @ world_blender @ B
#   regular nodes:   B = C^T             (geometry is stored as C @ v)
#   lights/cameras:  B = F = diag(1,1,-1) (Blender looks down -Z, Unity down +Z)
# local_unity = inv(B_parent) @ local_blender @ B_node, root parent inv(B) = C.
# ---------------------------------------------------------------------------
C4 = np.array([[-1, 0, 0, 0], [0, 0, 1, 0], [0, -1, 0, 0], [0, 0, 0, 1]], dtype=np.float64)
CT4 = C4.T.copy()
F4 = np.diag([1.0, 1.0, -1.0, 1.0])
C3 = C4[:3, :3].astype(np.float32)

BASIS_REGULAR = "regular"
BASIS_FORWARD = "forward"


def basis(kind):
    return F4 if kind == BASIS_FORWARD else CT4


def basis_inv(kind):
    return F4 if kind == BASIS_FORWARD else C4


def mat_np(m):
    return np.array(m, dtype=np.float64)


def conv_vec3(arr):
    """(n,3) blender -> unity."""
    a = np.asarray(arr, dtype=np.float32).reshape(-1, 3)
    out = np.empty_like(a)
    out[:, 0] = -a[:, 0]
    out[:, 1] = a[:, 2]
    out[:, 2] = -a[:, 1]
    return out


def decompose(m):
    """4x4 numpy (Unity space) -> (t, r[x,y,z,w], s) via mathutils."""
    mm = Matrix(m.tolist())
    t, q, s = mm.decompose()
    return [t.x, t.y, t.z], [q.x, q.y, q.z, q.w], [s.x, s.y, s.z]


def has_shear(m, eps=1e-4):
    a = m[:3, :3]
    lens = np.linalg.norm(a, axis=0)
    if np.any(lens < 1e-12):
        return False
    n = a / lens
    d = n.T @ n
    return np.max(np.abs(d - np.eye(3))) > eps


# ---------------------------------------------------------------------------
# Binary buffer
# ---------------------------------------------------------------------------
class BinWriter:
    def __init__(self):
        self.parts = []
        self.size = 0

    def add(self, arr):
        a = np.ascontiguousarray(arr)
        pad = (-self.size) % 16
        if pad:
            self.parts.append(b"\0" * pad)
            self.size += pad
        off = self.size
        b = a.tobytes()
        self.parts.append(b)
        self.size += len(b)
        return [off, len(b)]

    def write(self, path):
        with open(path, "wb") as f:
            for p in self.parts:
                f.write(p)


# ---------------------------------------------------------------------------
# PNG writer (RGBA8 / RGB8), no external dependencies
# ---------------------------------------------------------------------------
def write_png(path, pixels_u8):
    """pixels_u8: (h, w, c) uint8, row 0 = TOP. c in (3, 4)."""
    h, w, c = pixels_u8.shape
    color_type = 6 if c == 4 else 2
    raw = np.empty((h, w * c + 1), dtype=np.uint8)
    raw[:, 0] = 0
    raw[:, 1:] = pixels_u8.reshape(h, w * c)
    comp = zlib.compress(raw.tobytes(), 6)

    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n")
        f.write(chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, color_type, 0, 0, 0)))
        f.write(chunk(b"IDAT", comp))
        f.write(chunk(b"IEND", b""))


def linear_to_srgb(x):
    x = np.clip(x, 0.0, None)
    return np.where(x <= 0.0031308, x * 12.92, 1.055 * np.power(x, 1.0 / 2.4) - 0.055)


def safe_name(s):
    keep = "-_."
    out = "".join(ch if (ch.isalnum() or ch in keep) else "_" for ch in s)
    return out[:80] or "unnamed"


# ---------------------------------------------------------------------------
# Geometry Nodes modifier inputs (5.x RNA API, 4.x IDProperty fallback)
# ---------------------------------------------------------------------------
SUPPORTED_GN_SOCKETS = {
    "NodeSocketFloat": "float",
    "NodeSocketInt": "int",
    "NodeSocketBool": "bool",
    "NodeSocketVector": "vector",
    "NodeSocketColor": "color",
    "NodeSocketRotation": "vector",
    "NodeSocketString": "string",
    "NodeSocketMenu": "enum",
}


def gn_input_struct(mod, identifier):
    props = getattr(mod, "properties", None)
    if props is not None:
        inputs = getattr(props, "inputs", None)
        if inputs is not None:
            return getattr(inputs, identifier, None)
    return None


def gn_get(mod, identifier):
    s = gn_input_struct(mod, identifier)
    if s is not None:
        if getattr(s, "type", "VALUE") != "VALUE":
            return None, "attribute"
        return s.value, "value"
    try:
        return mod[identifier], "value"  # Blender 4.x
    except Exception:
        return None, "missing"


def gn_set(mod, identifier, value):
    s = gn_input_struct(mod, identifier)
    if s is not None:
        cur = s.value
        if hasattr(cur, "__len__") and not isinstance(cur, str):
            n = len(cur)
            v = list(value)[:n] + list(cur)[len(value):n]
            s.value = v
        elif isinstance(cur, bool):
            s.value = bool(value)
        elif isinstance(cur, int) and not isinstance(cur, bool):
            s.value = int(value)
        elif isinstance(cur, float):
            s.value = float(value)
        else:
            s.value = value
        return True
    try:
        cur = mod[identifier]
        if hasattr(cur, "__len__") and not isinstance(cur, str):
            mod[identifier] = list(value)[: len(cur)]
        else:
            mod[identifier] = type(cur)(value)
        return True
    except Exception:
        return False


def to_jsonable(v):
    if isinstance(v, (bool, int, float, str)) or v is None:
        if isinstance(v, float) and not math.isfinite(v):
            return 0.0
        return v
    if hasattr(v, "to_dict"):
        return to_jsonable(v.to_dict())
    if hasattr(v, "to_list"):
        return to_jsonable(v.to_list())
    if isinstance(v, dict):
        return {str(k): to_jsonable(x) for k, x in v.items()}
    if hasattr(v, "__len__"):
        try:
            return [to_jsonable(x) for x in v]
        except Exception:
            return str(v)
    if hasattr(v, "name"):
        return getattr(v, "name_full", v.name)
    return str(v)


# ---------------------------------------------------------------------------
# Exporter
# ---------------------------------------------------------------------------
DEFAULT_OPTIONS = {
    "scene": "",                 # empty = active scene
    "viewLayer": "",             # empty = first view layer (or active)
    "frame": None,               # None = current frame
    "useRenderSettings": False,  # evaluate modifiers with render visibility/levels
    "skipRenderHidden": True,    # skip objects with hide_render
    "exportHidden": True,        # export viewport-hidden objects (as inactive)
    "maxTextureSize": 4096,
    "maxSplines": 2000,
    "maxInstances": 2000000,
    "exportTangents": True,
    "vertexColorsSrgb": False,   # linear = what Blender's shader nodes see
    "exportAttributes": True,
    "readOnly": False,           # never modify the open file (used when running inside an interactive session)
    "exclude": [],               # object names (name_full) skipped together with their children
    "excludePatterns": [],       # wildcard patterns on object names (case-insensitive), e.g. "Unity-RecorderSessions*"
    "skipEmpty": False,          # skip empties/armatures with nothing exported below them
}

# custom properties that only carry export bookkeeping: they do not make an empty worth keeping
BOOKKEEPING_PROPS = {"unity_layer", "unity_static", "unity_id"}


class Exporter:
    def __init__(self, out_dir, options):
        self.out = out_dir
        self.opt = dict(DEFAULT_OPTIONS)
        self.opt.update({k: v for k, v in (options or {}).items() if v is not None or k == "frame"})
        self.bin = BinWriter()
        self.warnings = []
        self._warned = set()
        self.nodes = []
        self.meshes = []
        self.mesh_cache = {}
        self.materials = []
        self.material_cache = {}
        self.textures = []
        self.texture_cache = {}
        self.lights = []
        self.cameras = []
        self.gn_params = []
        self.dependencies = set()
        self.leaf_cache = {}
        self._vertex_color = None
        os.makedirs(os.path.join(out_dir, "textures"), exist_ok=True)

    # -- utils --------------------------------------------------------------
    def warn(self, msg, key=None):
        k = key or msg
        if k in self._warned:
            return
        self._warned.add(k)
        self.warnings.append(msg)
        print("[BlendScene] WARNING:", msg)

    # -- scene setup --------------------------------------------------------
    def setup(self):
        scene = bpy.context.scene
        if self.opt["scene"]:
            s = bpy.data.scenes.get(self.opt["scene"])
            if s is None:
                self.warn("Scene '%s' not found, using '%s'" % (self.opt["scene"], scene.name))
            else:
                scene = s
                try:
                    bpy.context.window.scene = s
                except Exception:
                    pass
        self.scene = scene
        vl = None
        if self.opt["viewLayer"]:
            vl = scene.view_layers.get(self.opt["viewLayer"])
        if vl is None:
            vl = bpy.context.view_layer if bpy.context.view_layer and bpy.context.view_layer.id_data == scene else scene.view_layers[0]
        self.view_layer = vl

        if self.opt["frame"] is not None and not self.opt["readOnly"]:
            scene.frame_set(int(self.opt["frame"]))

        # Record visibility, then make every exported object evaluable.
        self.visible = {}
        for ob in vl.objects:
            try:
                self.visible[ob.name_full] = ob.visible_get(view_layer=vl)
            except Exception:
                self.visible[ob.name_full] = True

        def unhide_lc(lc):
            if lc.exclude:
                return
            lc.hide_viewport = False
            lc.collection.hide_viewport = False
            for c in lc.children:
                unhide_lc(c)

        if self.opt["readOnly"]:
            return
        unhide_lc(vl.layer_collection)
        for ob in vl.objects:
            ob.hide_viewport = False
            try:
                ob.hide_set(False, view_layer=vl)
            except Exception:
                pass

        if self.opt["useRenderSettings"]:
            for ob in bpy.data.objects:
                for mod in ob.modifiers:
                    mod.show_viewport = mod.show_render
                    if mod.type in ("SUBSURF", "MULTIRES") and hasattr(mod, "render_levels"):
                        try:
                            mod.levels = mod.render_levels
                        except Exception:
                            pass

    def apply_overrides(self, overrides):
        for ov in overrides or []:
            ob = bpy.data.objects.get(ov.get("object", ""))
            if ob is None:
                self.warn("Override: object '%s' not found" % ov.get("object"))
                continue
            mod = ob.modifiers.get(ov.get("modifier", ""))
            if mod is None or mod.type != "NODES":
                self.warn("Override: GN modifier '%s' not found on '%s'" % (ov.get("modifier"), ob.name))
                continue
            if not gn_set(mod, ov.get("identifier", ""), ov.get("value")):
                self.warn("Override: input '%s' could not be set on %s/%s" % (ov.get("identifier"), ob.name, mod.name))
            ob.update_tag()

    # -- main ---------------------------------------------------------------
    def run(self, overrides=None):
        self.setup()
        if self.opt["readOnly"]:
            self.depsgraph = bpy.context.evaluated_depsgraph_get()
        else:
            self.apply_overrides(overrides)
            self.view_layer.update()
            self.depsgraph = self.view_layer.depsgraph
            self.depsgraph.update()

        objs = []
        for ob in self.view_layer.objects:
            if self.opt["skipRenderHidden"] and ob.hide_render:
                continue
            if not self.opt["exportHidden"] and not self.visible.get(ob.name_full, True):
                continue
            objs.append(ob)
        visible_set = {ob.name_full for ob in objs}

        # full hierarchy for the importer's object picker (before any filtering)
        self.hierarchy = []
        for ob in self.view_layer.objects:
            self.hierarchy.append({
                "id": ob.name_full, "name": ob.name,
                "parent": ob.parent.name_full if ob.parent is not None else "",
                "type": ob.type,
                "content": self.own_content(ob),
                "skipped": ob.name_full not in visible_set,
            })

        # explicit exclusions: the object and everything parented under it
        excl = set(self.opt.get("exclude") or [])
        pats = [p.strip().lower() for p in (self.opt.get("excludePatterns") or []) if p and p.strip()]
        ex_cache = {}

        def is_excluded(ob):
            k = ob.name_full
            if k not in ex_cache:
                ex_cache[k] = (k in excl or ob.name in excl
                               or any(fnmatch.fnmatchcase(ob.name.lower(), p) for p in pats)
                               or (ob.parent is not None and is_excluded(ob.parent)))
            return ex_cache[k]

        n0 = len(objs)
        objs = [ob for ob in objs if not is_excluded(ob)]
        self.excluded_count = n0 - len(objs)
        included = {ob.name_full for ob in objs}

        def export_parent(ob):
            p = ob.parent
            while p is not None and p.name_full not in included:
                p = p.parent
            return p

        # parents first
        order = []
        seen = set()

        def visit(ob):
            if ob.name_full in seen:
                return
            p = export_parent(ob)
            if p is not None:
                visit(p)
            seen.add(ob.name_full)
            order.append(ob)

        for ob in sorted(objs, key=lambda o: o.name_full):
            visit(ob)

        self.dupli = self.collect_legacy_duplis(order)

        self.empty_count = 0
        if self.opt.get("skipEmpty"):
            children = {}
            for ob in order:
                p = export_parent(ob)
                children.setdefault(p.name_full if p is not None else "", []).append(ob)
            keep = {}
            for ob in reversed(order):  # parents come first in 'order', so children are decided before them
                keep[ob.name_full] = (self.own_content(ob) or ob.name_full in self.dupli
                                      or any(keep.get(c.name_full) for c in children.get(ob.name_full, [])))
            self.empty_count = sum(1 for v in keep.values() if not v)
            order = [ob for ob in order if keep[ob.name_full]]

        node_index = {}
        for ob in order:
            try:
                idx = self.export_object(ob, export_parent(ob), node_index)
                node_index[ob.name_full] = idx
            except Exception as e:
                traceback.print_exc()
                self.warn("Object '%s' failed: %s" % (ob.name, e))

        self.write()

    # -- objects ------------------------------------------------------------
    def node_basis_kind(self, ob):
        return BASIS_FORWARD if ob.type in ("LIGHT", "CAMERA") else BASIS_REGULAR

    def export_object(self, ob, parent, node_index):
        ev = ob.evaluated_get(self.depsgraph)
        kind = self.node_basis_kind(ob)
        world = mat_np(ev.matrix_world)
        if parent is not None:
            pev = parent.evaluated_get(self.depsgraph)
            pw = mat_np(pev.matrix_world)
            try:
                local_b = np.linalg.inv(pw) @ world
            except np.linalg.LinAlgError:
                local_b = world
            binv_p = basis_inv(self.node_basis_kind(parent))
        else:
            local_b = world
            binv_p = C4
        local_u = binv_p @ local_b @ basis(kind)
        if has_shear(local_u):
            self.warn("Object '%s' has shear (non-uniform scale under rotation); Unity cannot represent it exactly" % ob.name)
        t, r, s = decompose(local_u)

        node = {
            "name": ob.name,
            "id": str(ob.get("unity_id", ob.name_full)) if self._has_idprops(ob) else ob.name_full,
            "parent": node_index.get(parent.name_full, -1) if parent is not None else -1,
            "type": ob.type,
            "active": bool(self.visible.get(ob.name_full, True)),
            "t": t, "r": r, "s": s,
        }
        props = self.custom_props(ob)
        if props:
            node["props"] = props

        if ob.type == "LIGHT":
            node["light"] = self.export_light(ev)
        elif ob.type == "CAMERA":
            node["camera"] = self.export_camera(ev)
            node["sceneCamera"] = self.scene.camera is not None and self.scene.camera.name_full == ob.name_full
        elif ob.type == "EMPTY":
            if ob.instance_type == "COLLECTION" and ob.instance_collection is not None:
                leaves = self.leaves_of_collection(ob.instance_collection, 0)
                self.attach_instances(node, leaves, ob)
        elif ob.type in ("MESH", "CURVE", "SURFACE", "FONT", "META", "CURVES", "POINTCLOUD", "VOLUME", "GREASEPENCIL", "GPENCIL"):
            self.export_geometry_object(ob, ev, node)
        elif ob.type == "ARMATURE":
            self.warn("Armatures are exported as empties (skinning/animation not supported in v1); skinned meshes are exported in their current pose", key="armature")

        if ob.name_full in self.dupli:
            self.attach_instances(node, self.dupli[ob.name_full], ob)

        self.export_gn_params(ob)
        self.nodes.append(node)
        return len(self.nodes) - 1

    def own_content(self, ob):
        """True if the object itself produces something in Unity (geometry, light, camera, instances, user props)."""
        if ob.type == "EMPTY":
            if ob.instance_type == "COLLECTION" and ob.instance_collection is not None:
                return True
        elif ob.type != "ARMATURE":
            return True
        return any(k not in BOOKKEEPING_PROPS for k in self.custom_props(ob))

    def _has_idprops(self, ob):
        try:
            ob.keys()
            return True
        except Exception:
            return False

    def custom_props(self, ob):
        out = {}
        try:
            for k in ob.keys():
                if k.startswith("_") or k in ("cycles",):
                    continue
                try:
                    out[k] = to_jsonable(ob[k])
                except Exception:
                    pass
        except Exception:
            pass
        return out

    def object_mesh_key(self, ob):
        """Objects sharing mesh data without modifiers/shape keys share one Unity mesh."""
        share = (ob.type == "MESH" and not any(m.show_viewport for m in ob.modifiers)
                 and ob.data is not None and not ob.data.shape_keys)
        if share:
            return ("data", ob.data.name_full), ob.data.name
        return ("obj", ob.name_full), ob.name

    def export_geometry_object(self, ob, ev, node):
        try:
            gs = ev.evaluated_geometry()
        except Exception as e:
            self.warn("Object '%s': cannot evaluate geometry (%s)" % (ob.name, e))
            return
        if gs.mesh is not None and len(gs.mesh.polygons) > 0:
            mats = [s.material for s in ob.material_slots] or list(gs.mesh.materials)
            key, mname = self.object_mesh_key(ob)
            mat_idx = self.mat_indices(mats, max(len(gs.mesh.materials), 1))
            mi = self.export_mesh(gs.mesh, key, mname, self.preferred_color(mat_idx))
            if mi is not None:
                node["mesh"] = mi
                node["materials"] = self.mat_indices(mats, self.meshes[mi]["submeshCount"])

        # splines
        splines = []
        if ob.type == "CURVE":
            splines = self.splines_from_legacy(ob.data)
        elif gs.curves is not None:
            splines = self.splines_from_curves(gs.curves, ob.name)
        if splines:
            node["splines"] = splines

        if gs.pointcloud is not None and len(gs.pointcloud.points) > 0:
            self.warn("Object '%s': point clouds / gaussian splats are not imported in v1" % ob.name, key="pc:" + ob.name)
        if gs.volume is not None:
            self.warn("Object '%s': volumes are not imported" % ob.name, key="vol:" + ob.name)
        if getattr(gs, "grease_pencil", None) is not None:
            self.warn("Object '%s': grease pencil is not imported" % ob.name, key="gp:" + ob.name)

        leaves = self.leaves_of_gs_instances(gs, 0)
        if leaves:
            self.attach_instances(node, leaves, ob)

    # -- instances ----------------------------------------------------------
    # A "leaf" is (kind, key, mats) where mats is (k,4,4) blender-space matrices relative
    # to the owner. kind == "mesh": key = (mesh_index, (material indices...))
    #               kind == "light": key = light_index
    def leaves_of_object(self, ob, depth):
        if depth > 12:
            self.warn("Instance nesting too deep, truncated", key="depth")
            return []
        ob = ob.original if getattr(ob, "is_evaluated", False) else ob
        ck = ("ob", ob.name_full)
        if ck in self.leaf_cache:
            return self.leaf_cache[ck]
        ev = ob.evaluated_get(self.depsgraph)
        eye = np.eye(4)[None]
        leaves = []
        if ob.type == "LIGHT":
            leaves.append(("light", self.export_light(ev), eye))
        elif ob.type == "EMPTY" and ob.instance_type == "COLLECTION" and ob.instance_collection is not None:
            leaves += self.leaves_of_collection(ob.instance_collection, depth + 1)
        elif ob.type in ("MESH", "CURVE", "SURFACE", "FONT", "META", "CURVES", "POINTCLOUD", "VOLUME"):
            try:
                gs = ev.evaluated_geometry()
            except Exception:
                gs = None
            if gs is not None:
                if gs.mesh is not None and len(gs.mesh.polygons) > 0:
                    mats = [s.material for s in ob.material_slots] or list(gs.mesh.materials)
                    key, mname = self.object_mesh_key(ob)
                    mi = self.export_mesh(gs.mesh, key, mname)
                    if mi is not None:
                        leaves.append(("mesh", (mi, tuple(self.mat_indices(mats, self.meshes[mi]["submeshCount"]))), eye))
                leaves += self.leaves_of_gs_instances(gs, depth + 1)
        self.leaf_cache[ck] = leaves
        return leaves

    def leaves_of_collection(self, coll, depth):
        ck = ("coll", coll.name_full)
        if ck in self.leaf_cache:
            return self.leaf_cache[ck]
        off = np.eye(4)
        off[:3, 3] = -np.array(coll.instance_offset)
        leaves = []
        for ob in coll.all_objects:
            if self.opt["skipRenderHidden"] and ob.hide_render:
                continue
            ev = ob.evaluated_get(self.depsgraph)
            m = off @ mat_np(ev.matrix_world)
            for k, key, mats in self.leaves_of_object(ob, depth + 1):
                leaves.append((k, key, m[None] @ mats))
        self.leaf_cache[ck] = leaves
        return leaves

    def leaves_of_gs(self, gsref, depth):
        ck = ("gs", gsref.as_pointer() if hasattr(gsref, "as_pointer") else id(gsref))
        if ck in self.leaf_cache:
            return self.leaf_cache[ck]
        eye = np.eye(4)[None]
        leaves = []
        if gsref.mesh is not None and len(gsref.mesh.polygons) > 0:
            mi = self.export_mesh(gsref.mesh, ("gs", gsref.mesh.as_pointer()), gsref.name or "Instance")
            if mi is not None:
                mats = list(gsref.mesh.materials)
                leaves.append(("mesh", (mi, tuple(self.mat_indices(mats, self.meshes[mi]["submeshCount"]))), eye))
        if gsref.curves is not None:
            self.warn("Curves inside instances are not imported", key="instcurves")
        leaves += self.leaves_of_gs_instances(gsref, depth + 1)
        self.leaf_cache[ck] = leaves
        return leaves

    def leaves_of_gs_instances(self, gs, depth):
        if depth > 12:
            self.warn("Instance nesting too deep, truncated", key="depth")
            return []
        try:
            pc = gs.instances_pointcloud()
        except Exception:
            pc = None
        if pc is None or len(pc.points) == 0:
            return []
        n = len(pc.points)
        mats = np.empty(n * 16, dtype=np.float32)
        pc.attributes["instance_transform"].data.foreach_get("value", mats)
        mats = mats.reshape(n, 4, 4).transpose(0, 2, 1).astype(np.float64)  # column-major -> row-major
        ridx = np.empty(n, dtype=np.int32)
        pc.attributes[".reference_index"].data.foreach_get("value", ridx)
        refs = gs.instance_references()
        leaves = []
        for r in np.unique(ridx):
            if r < 0 or r >= len(refs) or refs[r] is None:
                continue
            ref = refs[r]
            if isinstance(ref, bpy.types.Object):
                sub = self.leaves_of_object(ref, depth + 1)
            elif isinstance(ref, bpy.types.Collection):
                sub = self.leaves_of_collection(ref, depth + 1)
            else:
                sub = self.leaves_of_gs(ref, depth + 1)
            sel = mats[ridx == r]
            for k, key, sm in sub:
                comb = np.einsum("aij,bjk->abik", sel, sm).reshape(-1, 4, 4)
                leaves.append((k, key, comb))
        return leaves

    def attach_instances(self, node, leaves, owner):
        groups = {}
        for k, key, mats in leaves:
            groups.setdefault((k, key), []).append(mats)
        out = node.setdefault("instances", [])
        total = 0
        for (k, key), lst in sorted(groups.items(), key=lambda x: str(x[0])):
            m = np.concatenate(lst, axis=0)
            total += len(m)
            if total > self.opt["maxInstances"]:
                self.warn("Object '%s': more than %d instances, truncated" % (owner.name, self.opt["maxInstances"]))
                break
            b = basis(BASIS_FORWARD if k == "light" else BASIS_REGULAR)
            u = np.einsum("ij,njk,kl->nil", C4, m, b).astype(np.float32)  # owner is a regular node
            entry = {"kind": k, "count": int(len(u)), "matrices": self.bin.add(u.reshape(-1, 16))}  # row-major
            if k == "mesh":
                entry["mesh"] = key[0]
                entry["materials"] = list(key[1])
            else:
                entry["light"] = key
            out.append(entry)

    def collect_legacy_duplis(self, objs):
        """Particle systems and vertex/face instancing (not part of the geometry set)."""
        owners = set()
        for ob in objs:
            if ob.instance_type in ("VERTS", "FACES"):
                owners.add(ob.name_full)
            for ps in getattr(ob, "particle_systems", []):
                if ps.settings.render_type in ("OBJECT", "COLLECTION"):
                    owners.add(ob.name_full)
        result = {}
        if not owners:
            return result
        for inst in self.depsgraph.object_instances:
            if not inst.is_instance or inst.parent is None:
                continue
            pname = inst.parent.original.name_full
            if pname not in owners:
                continue
            src = inst.instance_object.original if inst.instance_object is not None else None
            if src is None:
                continue
            pw = mat_np(inst.parent.matrix_world)
            try:
                rel = np.linalg.inv(pw) @ mat_np(inst.matrix_world)
            except np.linalg.LinAlgError:
                continue
            for k, key, sm in self.leaves_of_object(src, 1):
                result.setdefault(pname, []).append((k, key, rel[None] @ sm))
        return result

    # -- meshes -------------------------------------------------------------
    def mat_indices(self, mats, count):
        idx = []
        for i in range(max(count, 1)):
            m = mats[i] if i < len(mats) else None
            idx.append(self.export_material(m))
        return idx

    def preferred_color(self, mat_indices):
        for i in mat_indices:
            vc = self.materials[i].get("vertexColor") if 0 <= i < len(self.materials) else None
            if vc is not None:
                return vc
        return None

    def export_mesh(self, me, key, name, color_layer=None):
        if key in self.mesh_cache:
            return self.mesh_cache[key]
        try:
            res = self._export_mesh(me, name, color_layer)
        except Exception as e:
            traceback.print_exc()
            self.warn("Mesh '%s' failed: %s" % (name, e))
            res = None
        self.mesh_cache[key] = res
        return res

    def _export_mesh(self, me, name, color_layer=None):
        me.calc_loop_triangles()
        nv, nl, nt = len(me.vertices), len(me.loops), len(me.loop_triangles)
        if nt == 0:
            return None
        pos = np.empty(nv * 3, np.float32)
        me.vertices.foreach_get("co", pos)
        loop_v = np.empty(nl, np.int32)
        me.loops.foreach_get("vertex_index", loop_v)
        normals = np.empty(nl * 3, np.float32)
        me.corner_normals.foreach_get("vector", normals)
        tris = np.empty(nt * 3, np.int32)
        me.loop_triangles.foreach_get("loops", tris)
        tri_mat = np.empty(nt, np.int32)
        me.loop_triangles.foreach_get("material_index", tri_mat)
        tri_poly = np.empty(nt, np.int32)
        me.loop_triangles.foreach_get("polygon_index", tri_poly)

        columns = []   # list of (name, ncomp, array (nl, ncomp))
        layout = {}

        columns.append(("position", 3, conv_vec3(pos)[loop_v]))
        columns.append(("normal", 3, conv_vec3(normals)))

        # UV maps (active render first) -> uv0..uvN
        uv_layers = list(me.uv_layers)
        active = next((u for u in uv_layers if u.active_render), None)
        if active is not None:
            uv_layers.remove(active)
            uv_layers.insert(0, active)
        uv_names = []
        uv_channel = 0
        for uv in uv_layers[:8]:
            a = np.empty(nl * 2, np.float32)
            uv.uv.foreach_get("vector", a)
            columns.append(("uv%d" % uv_channel, 2, a.reshape(nl, 2)))
            uv_names.append(uv.name)
            uv_channel += 1
        if len(me.uv_layers) > 8:
            self.warn("Mesh '%s': more than 8 UV maps, extra ignored" % name)

        # tangents (MikkTSpace from Blender, only tris/quads supported by Blender)
        if self.opt["exportTangents"] and uv_names:
            try:
                ptot = np.empty(len(me.polygons), np.int32)
                me.polygons.foreach_get("loop_total", ptot)
                if ptot.size and ptot.max() <= 4:
                    me.calc_tangents(uvmap=uv_names[0])
                    tan = np.empty(nl * 3, np.float32)
                    me.loops.foreach_get("tangent", tan)
                    sign = np.empty(nl, np.float32)
                    me.loops.foreach_get("bitangent_sign", sign)
                    t4 = np.empty((nl, 4), np.float32)
                    t4[:, :3] = conv_vec3(tan)
                    t4[:, 3] = -sign  # mirrored basis flips the bitangent
                    columns.append(("tangent", 4, t4))
                    try:
                        me.free_tangents()
                    except Exception:
                        pass
            except Exception as e:
                self.warn("Mesh '%s': tangents not exported (%s)" % (name, e), key="tan:" + name)

        # vertex color (render color attribute)
        color_names = [c.name for c in me.color_attributes]
        if len(me.color_attributes):
            ca = me.color_attributes.get(color_layer) if color_layer else None
            if ca is None:
                ci = me.color_attributes.render_color_index
                ca = me.color_attributes[ci if 0 <= ci < len(me.color_attributes) else 0]
            n = len(ca.data)
            col = np.empty(n * 4, np.float32)
            ca.data.foreach_get("color_srgb" if self.opt["vertexColorsSrgb"] else "color", col)
            col = col.reshape(n, 4)
            if ca.domain == "POINT":
                col = col[loop_v]
            elif ca.domain != "CORNER":
                col = None
            if col is not None:
                columns.append(("color", 4, col))

        # Named attributes (e.g. written by Geometry Nodes) -> free UV channels as Vector4
        attr_map = []
        if self.opt["exportAttributes"]:
            skip = set(uv_names) | set(color_names) | {
                "position", "material_index", "sharp_face", "sharp_edge", "crease_vert", "crease_edge",
                "bevel_weight_vert", "bevel_weight_edge", "custom_normal", "normal", "UVMap",
            }
            ch = max(uv_channel, 2)  # keep uv1 free for lightmaps when possible
            for at in me.attributes:
                if at.name.startswith(".") or at.name in skip:
                    continue
                if getattr(at, "is_internal", False) or getattr(at, "is_required", False):
                    continue
                if at.domain not in ("POINT", "CORNER", "FACE"):
                    continue
                comp = {"FLOAT": 1, "INT": 1, "BOOLEAN": 1, "INT8": 1, "FLOAT2": 2, "INT32_2D": 2,
                        "FLOAT_VECTOR": 3, "FLOAT_COLOR": 4, "BYTE_COLOR": 4, "QUATERNION": 4}.get(at.data_type)
                if comp is None:
                    continue
                if ch >= 8:
                    self.warn("Mesh '%s': no free UV channel for attribute '%s'" % (name, at.name))
                    continue
                n = len(at.data)
                prop = {"FLOAT_VECTOR": "vector", "FLOAT2": "vector", "INT32_2D": "value", "FLOAT_COLOR": "color",
                        "BYTE_COLOR": "color", "QUATERNION": "value"}.get(at.data_type, "value")
                try:
                    if at.data_type in ("BOOLEAN", "INT", "INT8", "INT32_2D"):
                        raw = np.empty(n * comp, np.int32 if at.data_type != "BOOLEAN" else bool)
                    else:
                        raw = np.empty(n * comp, np.float32)
                    at.data.foreach_get(prop, raw)
                    raw = raw.astype(np.float32).reshape(n, comp)
                except Exception:
                    continue
                if at.domain == "POINT":
                    raw = raw[loop_v]
                elif at.domain == "FACE":
                    poly_of_loop = np.repeat(np.arange(len(me.polygons)), np.diff(np.append(self._loop_starts(me), nl)))
                    raw = raw[poly_of_loop]
                v4 = np.zeros((nl, 4), np.float32)
                v4[:, :comp] = raw
                columns.append(("uv%d" % ch, 4, v4))
                attr_map.append({"name": at.name, "channel": ch, "components": comp, "domain": at.domain})
                ch += 1

        # dedupe corners into vertices
        data = np.concatenate([c[2].reshape(nl, c[1]) for c in columns], axis=1).astype(np.float32)
        data[data == 0.0] = 0.0  # normalize -0.0
        row = data.view(np.dtype((np.void, data.dtype.itemsize * data.shape[1]))).ravel()
        _, first, inverse = np.unique(row, return_index=True, return_inverse=True)
        order = np.argsort(first)
        remap = np.empty_like(order)
        remap[order] = np.arange(len(order))
        verts = data[first[order]]
        corner_to_vert = remap[inverse.ravel()]
        nverts = len(verts)

        idx = corner_to_vert[tris].reshape(nt, 3)[:, [0, 2, 1]]  # flip winding
        nslots = max(len(me.materials), 1)
        tri_mat = np.clip(tri_mat, 0, nslots - 1)
        sort = np.argsort(tri_mat, kind="stable")
        idx = idx[sort]
        tri_mat = tri_mat[sort]
        submeshes = []
        for s in range(nslots):
            lo = int(np.searchsorted(tri_mat, s, "left"))
            hi = int(np.searchsorted(tri_mat, s, "right"))
            submeshes.append({"start": lo * 3, "count": (hi - lo) * 3})

        streams = {}
        c0 = 0
        for cname, ncomp, _ in columns:
            streams[cname] = {"components": ncomp, "data": self.bin.add(verts[:, c0:c0 + ncomp].copy())}
            c0 += ncomp
        if nverts > 65535:
            ib = self.bin.add(idx.astype(np.uint32).ravel())
            ifmt = 32
        else:
            ib = self.bin.add(idx.astype(np.uint16).ravel())
            ifmt = 16

        mesh = {
            "name": name,
            "vertexCount": int(nverts),
            "indexFormat": ifmt,
            "indices": ib,
            "submeshCount": nslots,
            "submeshes": submeshes,
            "streams": streams,
            "uvNames": uv_names,
            "attributes": attr_map,
        }
        self.meshes.append(mesh)
        return len(self.meshes) - 1

    @staticmethod
    def _loop_starts(me):
        ls = np.empty(len(me.polygons), np.int32)
        me.polygons.foreach_get("loop_start", ls)
        return ls

    # -- splines ------------------------------------------------------------
    def _spline_entry(self, kind, closed, pts_b, tin_b=None, tout_b=None):
        e = {"type": kind, "closed": bool(closed), "count": int(len(pts_b)),
             "points": self.bin.add(conv_vec3(pts_b))}
        if tin_b is not None:
            e["tangentsIn"] = self.bin.add(conv_vec3(tin_b))
            e["tangentsOut"] = self.bin.add(conv_vec3(tout_b))
        return e

    def splines_from_legacy(self, cu):
        out = []
        for sp in cu.splines[: self.opt["maxSplines"]]:
            if sp.type == "BEZIER":
                n = len(sp.bezier_points)
                co = np.empty(n * 3, np.float32); sp.bezier_points.foreach_get("co", co)
                hl = np.empty(n * 3, np.float32); sp.bezier_points.foreach_get("handle_left", hl)
                hr = np.empty(n * 3, np.float32); sp.bezier_points.foreach_get("handle_right", hr)
                co, hl, hr = co.reshape(n, 3), hl.reshape(n, 3), hr.reshape(n, 3)
                out.append(self._spline_entry("bezier", sp.use_cyclic_u, co, hl - co, hr - co))
            else:
                n = len(sp.points)
                co = np.empty(n * 4, np.float32); sp.points.foreach_get("co", co)
                co = co.reshape(n, 4)[:, :3]
                kind = "poly" if sp.type == "POLY" else "nurbs"
                if kind == "nurbs":
                    self.warn("NURBS splines are approximated with auto-smooth knots", key="nurbs")
                out.append(self._spline_entry(kind, sp.use_cyclic_u, co))
        if len(cu.splines) > self.opt["maxSplines"]:
            self.warn("Curve '%s': more than %d splines, truncated" % (cu.name, self.opt["maxSplines"]))
        return out

    def splines_from_curves(self, cv, owner):
        nc = len(cv.curves)
        if nc == 0:
            return []
        if nc > self.opt["maxSplines"]:
            self.warn("'%s': %d curves (hair?) exceed maxSplines=%d, truncated" % (owner, nc, self.opt["maxSplines"]))
            nc = self.opt["maxSplines"]
        npnt = len(cv.points)
        pos = np.empty(npnt * 3, np.float32)
        cv.attributes["position"].data.foreach_get("vector", pos)
        pos = pos.reshape(npnt, 3)
        first = np.empty(len(cv.curves), np.int32); cv.curves.foreach_get("first_point_index", first)
        length = np.empty(len(cv.curves), np.int32); cv.curves.foreach_get("points_length", length)

        def attr(name, dtype, comp, prop):
            a = cv.attributes.get(name)
            if a is None:
                return None
            arr = np.empty(len(a.data) * comp, dtype)
            a.data.foreach_get(prop, arr)
            return arr.reshape(len(a.data), comp) if comp > 1 else arr

        ctype = attr("curve_type", np.int32, 1, "value")
        cyclic = attr("cyclic", bool, 1, "value")
        hl = attr("handle_left", np.float32, 3, "vector")
        hr = attr("handle_right", np.float32, 3, "vector")
        out = []
        for i in range(nc):
            a, b = first[i], first[i] + length[i]
            t = int(ctype[i]) if ctype is not None else 1
            cyc = bool(cyclic[i]) if cyclic is not None else False
            p = pos[a:b]
            if t == 2 and hl is not None and hr is not None:
                out.append(self._spline_entry("bezier", cyc, p, hl[a:b] - p, hr[a:b] - p))
            elif t == 0:
                out.append(self._spline_entry("catmull", cyc, p))
            elif t == 3:
                self.warn("NURBS curves are approximated with auto-smooth knots", key="nurbs")
                out.append(self._spline_entry("nurbs", cyc, p))
            else:
                out.append(self._spline_entry("poly", cyc, p))
        return out

    # -- lights / cameras -----------------------------------------------------
    def export_light(self, ev):
        key = ("light", ev.data.name_full)
        if key in self.material_cache:
            return self.material_cache[key]
        li = ev.data
        color = list(li.color)
        if getattr(li, "use_temperature", False):
            tc = list(li.temperature_color)
            color = [color[i] * tc[i] for i in range(3)]
        power = li.energy * (2.0 ** getattr(li, "exposure", 0.0))
        d = {
            "name": li.name,
            "type": li.type,               # POINT SPOT SUN AREA
            "color": color,                # linear
            "power": power,                # W (W/m^2 for SUN)
            "shadows": bool(li.use_shadow),
            "radius": float(getattr(li, "shadow_soft_size", 0.0)),
            "range": float(li.cutoff_distance) if getattr(li, "use_custom_distance", False) else 0.0,
            "diffuse": float(getattr(li, "diffuse_factor", 1.0)),
            "specular": float(getattr(li, "specular_factor", 1.0)),
        }
        if li.type == "SPOT":
            d["spotAngle"] = math.degrees(li.spot_size)
            d["spotBlend"] = float(li.spot_blend)
        elif li.type == "SUN":
            d["angle"] = math.degrees(getattr(li, "angle", 0.0))
        elif li.type == "AREA":
            d["shape"] = li.shape
            sx = li.size
            sy = li.size_y if li.shape in ("RECTANGLE", "ELLIPSE") else li.size
            d["size"] = [sx, sy]
            area = sx * sy * (math.pi / 4.0 if li.shape in ("DISK", "ELLIPSE") else 1.0)
            d["area"] = area
            d["normalize"] = bool(getattr(li, "normalize", True))
            if not d["normalize"]:
                d["power"] = power * area
        self.lights.append(d)
        idx = len(self.lights) - 1
        self.material_cache[key] = idx
        return idx

    def export_camera(self, ev):
        cam = ev.data
        r = self.scene.render
        rx = r.resolution_x * r.pixel_aspect_x
        ry = r.resolution_y * r.pixel_aspect_y
        aspect = rx / ry if ry else 1.0
        fit = cam.sensor_fit
        if fit == "AUTO":
            fit = "HORIZONTAL" if rx >= ry else "VERTICAL"
            sensor = cam.sensor_width
        else:
            sensor = cam.sensor_width if fit == "HORIZONTAL" else cam.sensor_height
        if fit == "HORIZONTAL":
            sw, sh = sensor, sensor / aspect
        else:
            sw, sh = sensor * aspect, sensor
        vfov = 2.0 * math.degrees(math.atan((sh * 0.5) / cam.lens)) if cam.type == "PERSP" else 0.0
        ortho = cam.ortho_scale * 0.5 * (1.0 / aspect if aspect >= 1.0 else 1.0)
        d = {
            "name": cam.name,
            "projection": "ortho" if cam.type == "ORTHO" else "persp",
            "focalLength": cam.lens,
            "sensor": [sw, sh],
            "gateFit": fit,
            "verticalFov": vfov,
            "orthoSize": ortho,
            "near": cam.clip_start,
            "far": cam.clip_end,
            "shift": [cam.shift_x, cam.shift_y],
            "aspect": aspect,
        }
        if cam.type == "PANO":
            self.warn("Panoramic camera '%s' exported as perspective" % cam.name)
        self.cameras.append(d)
        return len(self.cameras) - 1

    # -- GN params ----------------------------------------------------------
    def export_gn_params(self, ob):
        for mod in ob.modifiers:
            if mod.type != "NODES" or mod.node_group is None:
                continue
            for item in mod.node_group.interface.items_tree:
                if getattr(item, "item_type", "") != "SOCKET" or item.in_out != "INPUT":
                    continue
                kind = SUPPORTED_GN_SOCKETS.get(item.socket_type)
                if kind is None:
                    continue
                value, state = gn_get(mod, item.identifier)
                if state != "value":
                    continue
                p = {"object": ob.name, "modifier": mod.name, "identifier": item.identifier,
                     "name": item.name, "type": kind, "value": to_jsonable(value),
                     "description": getattr(item, "description", "")}
                if kind in ("float", "int", "vector"):
                    for a, b in (("min", "min_value"), ("max", "max_value")):
                        if hasattr(item, b):
                            p[a] = to_jsonable(getattr(item, b))
                if kind == "enum":
                    s = gn_input_struct(mod, item.identifier)
                    try:
                        items = s.bl_rna.properties["value"].enum_items
                        p["options"] = [[e.identifier, e.name] for e in items]
                    except Exception:
                        continue
                if kind in ("vector", "color") and not isinstance(p["value"], list):
                    continue
                self.gn_params.append(p)

    # -- materials ----------------------------------------------------------
    def export_material(self, mat):
        key = ("mat", mat.name_full if mat else None)
        if key in self.material_cache:
            return self.material_cache[key]
        try:
            d = self._export_material(mat)
        except Exception as e:
            traceback.print_exc()
            self.warn("Material '%s' failed: %s" % (mat.name if mat else "?", e))
            d = {"name": mat.name if mat else "Default", "source": "fallback", "baseColor": [0.8, 0.8, 0.8, 1.0],
                 "metallic": 0.0, "roughness": 0.5, "emission": [0, 0, 0], "maps": {}, "blend": "opaque",
                 "doubleSided": False, "normalScale": 1.0}
        self.materials.append(d)
        idx = len(self.materials) - 1
        self.material_cache[key] = idx
        return idx

    def _export_material(self, mat):
        d = {"name": mat.name if mat else "Default", "source": "fallback",
             "baseColor": [0.8, 0.8, 0.8, 1.0], "metallic": 0.0, "roughness": 0.5,
             "emission": [0.0, 0.0, 0.0], "normalScale": 1.0, "maps": {}, "blend": "opaque",
             "alphaCutoff": 0.5, "doubleSided": False, "notes": []}
        if mat is None:
            return d
        # custom properties: 'unity_shader' picks the Unity shader, '_Name' properties are set on the Unity material
        props = {}
        try:
            for k in mat.keys():
                if k.startswith("_") and not k.startswith("__") or k in ("unity_shader", "unity_material"):
                    props[k] = to_jsonable(mat[k])
        except Exception:
            pass
        if "unity_shader" in props:
            d["unityShader"] = str(props.pop("unity_shader"))
        if "unity_material" in props:
            d["unityMaterial"] = str(props.pop("unity_material"))
        if props:
            d["props"] = props
        d["doubleSided"] = not mat.use_backface_culling
        d["baseColor"] = list(mat.diffuse_color)
        d["metallic"] = float(mat.metallic)
        d["roughness"] = float(mat.roughness)
        nt = mat.node_tree
        if nt is None:
            return d
        out = None
        for n in nt.nodes:
            if n.type == "OUTPUT_MATERIAL" and n.is_active_output and n.target in ("ALL", "EEVEE"):
                out = n
                break
        if out is None:
            out = next((n for n in nt.nodes if n.type == "OUTPUT_MATERIAL"), None)
        if out is None or not out.inputs["Surface"].is_linked:
            return d
        sh = self.follow(out.inputs["Surface"].links[0].from_node)
        sh = self.find_bsdf(sh, 0)
        if sh is None:
            d["notes"].append("unsupported shader graph, viewport color used")
            self.warn("Material '%s': shader graph not recognized, using viewport display color" % mat.name)
            return d

        if sh.type == "EMISSION":
            d["source"] = "emission"
            col, ctex = self.socket_color(sh.inputs["Color"])
            strength = sh.inputs["Strength"].default_value
            d["baseColor"] = [0, 0, 0, 1]
            d["emission"] = [c * strength for c in col[:3]]
            if ctex:
                d["maps"]["emission"] = self.texture_from([ctex] * 3 + [None], srgb=True)
            return d

        d["source"] = "principled" if sh.type == "BSDF_PRINCIPLED" else sh.type.lower()
        base_in = sh.inputs.get("Base Color") or sh.inputs.get("Color")
        self._vertex_color = None
        if base_in is not None and base_in.is_linked:
            bn = self.follow(base_in.links[0].from_node)
            if bn.type in ("VERTEX_COLOR", "ATTRIBUTE"):
                self._vertex_color = (bn.layer_name if bn.type == "VERTEX_COLOR" else bn.attribute_name) or ""
        col, ctex = self.socket_color(base_in) if self._vertex_color is None or base_in.links[0].from_node.type not in ("VERTEX_COLOR", "ATTRIBUTE") else (list(base_in.default_value), None)
        if self._vertex_color is not None:
            d["vertexColor"] = self._vertex_color
            if ctex is None:
                d["baseColor"][:3] = [1.0, 1.0, 1.0]
        alpha_in = sh.inputs.get("Alpha")
        alpha, atex = (1.0, None)
        if alpha_in is not None:
            alpha, atex = self.socket_scalar(alpha_in)
        if "vertexColor" not in d or ctex is not None:
            d["baseColor"] = [col[0], col[1], col[2], alpha]
        else:
            d["baseColor"][3] = alpha
        if ctex or atex:
            r = ctex
            d["maps"]["base"] = self.texture_from(
                [r and (r[0], "R"), r and (r[0], "G"), r and (r[0], "B"), atex], srgb=True,
                defaults=[1, 1, 1, 1], direct=ctex, direct_alpha=atex)
            if ctex:
                d["baseColor"][:3] = [1.0, 1.0, 1.0] if not ctex[2] else ctex[2]

        met_in, rough_in = sh.inputs.get("Metallic"), sh.inputs.get("Roughness")
        met, mtex = self.socket_scalar(met_in) if met_in is not None else (0.0, None)
        rough, rtex = self.socket_scalar(rough_in) if rough_in is not None else (0.5, None)
        d["metallic"], d["roughness"] = met, rough
        if mtex or rtex:
            # Unity mask: R metallic, G occlusion, B detail mask, A smoothness.
            # metallic / roughness in the manifest become the scale factors applied on top of the mask
            # (Unity: metallic = R * metallic, smoothness = A * (1 - roughness)).
            # A plain scale keeps the original channel and moves the scale into the factor (round-trips
            # shaders like RetroUberShader: R * _Metalnes, A * _Smoothnes); anything else is baked.
            ch_r = ch_a = None
            if mtex:
                a, b = mtex[5], mtex[6]
                if abs(b) < 1e-6 and 0.0 <= a <= 1.0:
                    ch_r, d["metallic"] = mtex[:5], a
                else:
                    ch_r, d["metallic"] = mtex, 1.0
            if rtex:
                a, b = rtex[5], rtex[6]          # roughness = a * c + b  ->  smoothness = -a * c + (1 - b)
                if abs(1.0 - b) < 1e-6 and -1.0 <= a <= 0.0:
                    ch_a, d["roughness"] = rtex[:5], 1.0 + a      # smoothness = k * c, k = -a
                else:                                             # bake smoothness = 1 - (a c + b)
                    ch_a, d["roughness"] = (rtex[0], rtex[1], False, rtex[3], rtex[4], -a, 1.0 - b), 0.0
            mi = self.texture_from([ch_r, None, None, ch_a], srgb=False,
                                   defaults=[1.0, 1.0, 1.0, 1.0], invert_a=False)
            d["maps"]["mask"] = mi
            if mi is not None:
                srcs = [t for t in (mtex, rtex) if t]
                if all(t[4] == "Closest" for t in srcs):
                    self.textures[mi]["filter"] = "point"
                if all(t[3] in ("EXTEND", "CLIP") for t in srcs):
                    self.textures[mi]["wrap"] = "clamp"

        n_in = sh.inputs.get("Normal")
        if n_in is not None and n_in.is_linked:
            nn = self.follow(n_in.links[0].from_node)
            if nn.type == "BUMP" and nn.inputs.get("Normal") is not None and nn.inputs["Normal"].is_linked:
                d["notes"].append("bump height ignored")
                nn = self.follow(nn.inputs["Normal"].links[0].from_node)
            if nn.type == "NORMAL_MAP":
                if nn.space != "TANGENT":
                    d["notes"].append("normal map space %s not supported" % nn.space)
                d["normalScale"] = float(nn.inputs["Strength"].default_value)
                _, ntex = self.socket_color(nn.inputs["Color"])
                if ntex:
                    d["maps"]["normal"] = self.texture_from([(ntex[0], "R"), (ntex[0], "G"), (ntex[0], "B"), None],
                                                            srgb=False, normal=True, direct=ntex)
            else:
                d["notes"].append("normal input from %s ignored" % nn.type)

        e_in = sh.inputs.get("Emission Color")
        s_in = sh.inputs.get("Emission Strength")
        if e_in is not None:
            ecol, etex = self.socket_color(e_in)
            es = s_in.default_value if s_in is not None and not s_in.is_linked else 1.0
            d["emission"] = [c * es for c in ecol[:3]]
            if etex:
                d["maps"]["emission"] = self.texture_from([(etex[0], "R"), (etex[0], "G"), (etex[0], "B"), None],
                                                          srgb=True, direct=etex)
                if etex[2] is None:
                    d["emission"] = [es, es, es]

        tr = sh.inputs.get("Transmission Weight")
        if tr is not None and not tr.is_linked and tr.default_value > 0.5:
            d["notes"].append("transmission approximated as transparency")
            d["baseColor"][3] = min(d["baseColor"][3], 0.25)

        method = getattr(mat, "surface_render_method", "DITHERED")
        if atex is not None:
            d["blend"] = "blend" if method == "BLENDED" else "clip"
        elif d["baseColor"][3] < 0.999:
            d["blend"] = "blend"
        if hasattr(mat, "alpha_threshold"):
            d["alphaCutoff"] = float(mat.alpha_threshold)
        return d

    def follow(self, node):
        guard = 0
        while node is not None and node.type == "REROUTE" and guard < 32:
            guard += 1
            if not node.inputs[0].is_linked:
                return node
            node = node.inputs[0].links[0].from_node
        return node

    def find_bsdf(self, node, depth):
        if node is None or depth > 8:
            return None
        if node.type in ("BSDF_PRINCIPLED", "BSDF_DIFFUSE", "EMISSION"):
            return node
        if node.type == "GROUP" and node.node_tree is not None:
            for n in node.node_tree.nodes:
                if n.type == "GROUP_OUTPUT":
                    for i in n.inputs:
                        if i.is_linked:
                            r = self.find_bsdf(self.follow(i.links[0].from_node), depth + 1)
                            if r is not None:
                                return r
        if node.type in ("MIX_SHADER", "ADD_SHADER"):
            for i in node.inputs:
                if i.is_linked and i.type == "SHADER":
                    r = self.find_bsdf(self.follow(i.links[0].from_node), depth + 1)
                    if r is not None and r.type != "EMISSION":
                        return r
            for i in node.inputs:
                if i.is_linked and i.type == "SHADER":
                    r = self.find_bsdf(self.follow(i.links[0].from_node), depth + 1)
                    if r is not None:
                        return r
        return None

    def trace_image(self, sock):
        """Return (image, channel 'RGB'|'R'|'G'|'B'|'A', tint or None, invert) for a linked socket."""
        if sock is None or not sock.is_linked:
            return None
        link = sock.links[0]
        node, out = link.from_node, link.from_socket
        channel = None
        tint = None
        invert = False
        aff_a, aff_b = 1.0, 0.0  # value = aff_a * (inner) + aff_b, for scalar Math nodes
        for _ in range(16):
            if node.type == "REROUTE":
                if not node.inputs[0].is_linked:
                    return None
                link = node.inputs[0].links[0]
                node, out = link.from_node, link.from_socket
                continue
            if node.type == "TEX_IMAGE":
                if node.image is None:
                    return None
                ch = "A" if out.name == "Alpha" else (channel or "RGB")
                if node.inputs["Vector"].is_linked:
                    vn = self.follow(node.inputs["Vector"].links[0].from_node)
                    if vn.type not in ("UVMAP", "TEX_COORD"):
                        self.warn("Texture '%s': UV transform node '%s' ignored" % (node.image.name, vn.type), key="uvx:" + node.image.name)
                return (node.image, ch, tint, invert, node.extension, node.interpolation, (aff_a, aff_b))
            if node.type in ("SEPARATE_COLOR", "SEPRGB", "SEPARATE_RGB"):
                m = {"Red": "R", "Green": "G", "Blue": "B", "R": "R", "G": "G", "B": "B"}
                if getattr(node, "mode", "RGB") != "RGB" or out.name not in m:
                    return None
                channel = m[out.name]
                inp = node.inputs[0]
                if not inp.is_linked:
                    return None
                link = inp.links[0]
                node, out = link.from_node, link.from_socket
                continue
            if node.type == "INVERT":
                invert = not invert
                inp = node.inputs.get("Color")
                if inp is None or not inp.is_linked:
                    return None
                link = inp.links[0]
                node, out = link.from_node, link.from_socket
                continue
            if node.type == "VECT_MATH" and node.operation == "MULTIPLY":
                ins = [i for i in node.inputs[:2]]
                vc = [i for i in ins if i.is_linked and self.follow(i.links[0].from_node).type in ("VERTEX_COLOR", "ATTRIBUTE")]
                img = [i for i in ins if i.is_linked and i not in vc]
                if vc:
                    vn = self.follow(vc[0].links[0].from_node)
                    self._vertex_color = (vn.layer_name if vn.type == "VERTEX_COLOR" else vn.attribute_name) or ""
                if not img:
                    unl = [i for i in ins if not i.is_linked]
                    if vc and unl:
                        return None
                    return None
                if len(img) == 1 and not vc:
                    other = [i for i in ins if not i.is_linked]
                    if other:
                        tint = list(other[0].default_value)[:3]
                link = img[0].links[0]
                node, out = link.from_node, link.from_socket
                continue
            if node.type == "MIX" and getattr(node, "data_type", "") == "RGBA" or node.type == "MIX_RGB":
                # common "texture * tint" pattern: take the linked color input, use the other as tint
                ins = [i for i in node.inputs if i.type == "RGBA"]
                vc = [i for i in ins if i.is_linked and self.follow(i.links[0].from_node).type in ("VERTEX_COLOR", "ATTRIBUTE")]
                if vc and getattr(node, "blend_type", "MIX") == "MULTIPLY":
                    vn = self.follow(vc[0].links[0].from_node)
                    self._vertex_color = (vn.layer_name if vn.type == "VERTEX_COLOR" else vn.attribute_name) or ""
                    ins = [i for i in ins if i not in vc]
                linked = [i for i in ins if i.is_linked]
                if not linked:
                    return None
                other = [i for i in ins if not i.is_linked]
                if other and getattr(node, "blend_type", "MIX") == "MULTIPLY":
                    tint = list(other[0].default_value)[:3]
                else:
                    self.warn("Mix node approximated in material graph", key="mixapprox")
                link = linked[0].links[0]
                node, out = link.from_node, link.from_socket
                continue
            if node.type in ("HUE_SAT", "BRIGHTCONTRAST", "GAMMA", "CURVE_RGB", "VALTORGB"):
                self.warn("Color adjustment node '%s' ignored" % node.type, key="adj:" + node.type)
                inp = next((i for i in node.inputs if i.is_linked and i.type in ("RGBA", "VALUE")), None)
                if inp is None:
                    return None
                link = inp.links[0]
                node, out = link.from_node, link.from_socket
                continue
            if node.type == "MATH" and node.operation in ("MULTIPLY", "ADD", "SUBTRACT"):
                i0, i1 = node.inputs[0], node.inputs[1]
                if i0.is_linked == i1.is_linked:
                    return None
                lin, const = (i0, i1) if i0.is_linked else (i1, i0)
                u = float(const.default_value)
                op = node.operation
                if op == "MULTIPLY":
                    c, d = u, 0.0
                elif op == "ADD":
                    c, d = 1.0, u
                elif lin is i1:  # u - x
                    c, d = -1.0, u
                else:            # x - u
                    c, d = 1.0, -u
                if invert:  # fold a pending INVERT (1 - y) into the transform
                    aff_a, aff_b, invert = -aff_a, aff_a + aff_b, False
                aff_a, aff_b = aff_a * c, aff_a * d + aff_b
                link = lin.links[0]
                node, out = link.from_node, link.from_socket
                continue
            if node.type == "NORMAL_MAP":
                return None
            return None
        return None

    def socket_color(self, sock):
        if sock is None:
            return [1, 1, 1, 1], None
        dv = list(sock.default_value) if hasattr(sock.default_value, "__len__") else [sock.default_value] * 3 + [1]
        if len(dv) == 3:
            dv.append(1.0)
        t = self.trace_image(sock)
        if t is None:
            if sock.is_linked:
                self.warn("Input '%s' driven by unsupported nodes, constant used" % sock.name, key="unsup:" + sock.name)
            return dv, None
        img, ch, tint, inv, ext, interp, aff = t
        if aff != (1.0, 0.0):
            self.warn("Math node on a color input ignored", key="mathcolor")
        return dv, (img, ch if ch != "RGB" else "RGB", tint, inv, ext, interp)

    def socket_scalar(self, sock):
        dv = float(sock.default_value) if not hasattr(sock.default_value, "__len__") else float(sock.default_value[0])
        t = self.trace_image(sock)
        if t is None:
            if sock.is_linked:
                self.warn("Input '%s' driven by unsupported nodes, constant used" % sock.name, key="unsup:" + sock.name)
            return dv, None
        img, ch, tint, inv, ext, interp, (a, b) = t
        if ch == "RGB":
            ch = "R"  # color -> float conversion in Blender is luminance; R is a good approximation for grayscale maps
        if inv:  # INVERT closest to the image: value = a * (1 - c) + b
            a, b = -a, a + b
        # value = a * channel + b (raw channel, no inversion left)
        return dv, (img, ch, False, ext, interp, a, b)

    # -- textures -------------------------------------------------------------
    def image_pixels(self, img):
        """(h, w, 4) float32, row 0 = bottom (Blender order)."""
        w, h = img.size
        if w == 0 or h == 0:
            raise RuntimeError("image has no pixels (missing file?)")
        c = img.channels
        px = np.empty(w * h * c, np.float32)
        img.pixels.foreach_get(px)
        px = px.reshape(h, w, c)
        if c == 4:
            return px
        out = np.ones((h, w, 4), np.float32)
        if c >= 3:
            out[..., :3] = px[..., :3]
        elif c == 2:
            out[..., :3] = px[..., :1]
            out[..., 3] = px[..., 1]
        else:
            out[..., :3] = px[..., :1]
        return out

    def image_path(self, img):
        if img.source != "FILE" or img.packed_file is not None:
            return None
        p = bpy.path.abspath(img.filepath, library=img.library)
        return os.path.normpath(p) if p and os.path.isfile(p) else None

    def texture_from(self, chans, srgb, defaults=(1, 1, 1, 1), normal=False, direct=None, direct_alpha=None, invert_a=False):
        """
        chans: 4 entries for R,G,B,A; each None or (image, channel[, invert, ...]).
        direct: (image, 'RGB', ...) when the whole RGB comes from one image -> try to copy file as-is.
        """
        def src(c):
            if c is None:
                return None
            img, ch = c[0], c[1]
            inv = c[2] if len(c) > 2 and isinstance(c[2], bool) else False
            a, b = (float(c[5]), float(c[6])) if len(c) > 6 else (1.0, 0.0)
            return (img, ch, inv, a, b)

        S = [src(c) for c in chans]
        # Fast path: full RGB(A) from one image without modification -> copy the original file
        if direct is not None and direct[1] == "RGB" and not direct[3]:
            img = direct[0]
            alpha_ok = direct_alpha is None or (direct_alpha[0] == img and direct_alpha[1] == "A" and tuple(direct_alpha[5:7] or (1.0, 0.0)) == (1.0, 0.0))
            if alpha_ok:
                return self.texture_direct(img, srgb, normal, direct[4] if len(direct) > 4 else "REPEAT",
                                           direct[5] if len(direct) > 5 else "Linear")
        key = ("tex", tuple((s[0].name_full, s[1], s[2], round(s[3], 5), round(s[4], 5)) if s else None for s in S), tuple(defaults), invert_a, srgb, normal)
        if key in self.texture_cache:
            return self.texture_cache[key]
        imgs = [s[0] for s in S if s]
        if not imgs:
            return None
        try:
            pix = {}
            size = None
            for im in imgs:
                if im.name_full not in pix:
                    pix[im.name_full] = self.image_pixels(im)
                    hh, ww = pix[im.name_full].shape[:2]
                    if size is None or ww * hh > size[0] * size[1]:
                        size = (ww, hh)
            W, H = size
            out = np.empty((H, W, 4), np.float32)
            for i in range(4):
                s = S[i]
                if s is None:
                    out[..., i] = defaults[i]
                    continue
                p = pix[s[0].name_full]
                if p.shape[0] != H or p.shape[1] != W:
                    yi = (np.arange(H) * p.shape[0] // H)
                    xi = (np.arange(W) * p.shape[1] // W)
                    p = p[yi][:, xi]
                ch = s[1]
                if ch == "A":
                    v = p[..., 3]
                elif ch in ("R", "G", "B"):
                    v = p[..., "RGB".index(ch)]
                else:
                    v = p[..., 0]
                if s[0].is_float and srgb and i < 3:
                    v = linear_to_srgb(v)
                if s[2]:
                    v = 1.0 - v
                if s[3] != 1.0 or s[4] != 0.0:
                    v = np.clip(s[3] * v + s[4], 0.0, 1.0)
                out[..., i] = v
            if invert_a and S[3] is not None:
                out[..., 3] = 1.0 - out[..., 3]
            elif invert_a:
                out[..., 3] = 1.0 - defaults[3]
            name = "_".join(safe_name(im.name) for im in dict.fromkeys(imgs))
            suffix = "mask" if (invert_a or (not srgb and not normal)) else ("normal" if normal else "color")
            res = self.write_texture_pixels(out, "%s_%s" % (name, suffix), srgb, normal, W, H)
        except Exception as e:
            self.warn("Texture build failed (%s): %s" % (",".join(i.name for i in imgs), e))
            res = None
        self.texture_cache[key] = res
        return res

    def texture_direct(self, img, srgb, normal, extension, interpolation):
        key = ("direct", img.name_full, srgb, normal, extension, interpolation)
        if key in self.texture_cache:
            return self.texture_cache[key]
        res = None
        try:
            maxs = int(self.opt["maxTextureSize"] or 0)
            w, h = img.size
            if img.source == "TILED":
                self.warn("UDIM image '%s' not supported, first tile used" % img.name)
            path = self.image_path(img)
            ext = os.path.splitext(path)[1].lower() if path else ""
            fits = maxs <= 0 or max(w, h) <= maxs
            if path and ext in (".png", ".jpg", ".jpeg") and fits:
                fn = "%03d_%s%s" % (len(self.textures), safe_name(img.name), ext)
                shutil.copyfile(path, os.path.join(self.out, "textures", fn))
                self.dependencies.add(path)
                res = self.add_texture(fn, img.name, srgb, normal, w, h)
            elif img.packed_file is not None and img.file_format in ("PNG", "JPEG") and fits and img.source == "FILE":
                ext = ".png" if img.file_format == "PNG" else ".jpg"
                fn = "%03d_%s%s" % (len(self.textures), safe_name(img.name), ext)
                with open(os.path.join(self.out, "textures", fn), "wb") as f:
                    f.write(img.packed_file.data)
                res = self.add_texture(fn, img.name, srgb, normal, w, h)
            else:
                px = self.image_pixels(img)
                if img.is_float and srgb:
                    px = px.copy()
                    px[..., :3] = linear_to_srgb(px[..., :3])
                if path:
                    self.dependencies.add(path)
                res = self.write_texture_pixels(px, safe_name(img.name), srgb, normal, w, h)
        except Exception as e:
            self.warn("Image '%s' could not be exported: %s" % (img.name, e))
        if res is not None:
            self.textures[res]["wrap"] = {"REPEAT": "repeat", "EXTEND": "clamp", "CLIP": "clamp", "MIRROR": "mirror"}.get(extension, "repeat")
            self.textures[res]["filter"] = "point" if interpolation == "Closest" else "bilinear"
        self.texture_cache[key] = res
        return res

    def write_texture_pixels(self, px, name, srgb, normal, w, h):
        maxs = int(self.opt["maxTextureSize"] or 0)
        while maxs > 0 and max(px.shape[0], px.shape[1]) > maxs and px.shape[0] % 2 == 0 and px.shape[1] % 2 == 0:
            px = 0.25 * (px[0::2, 0::2] + px[1::2, 0::2] + px[0::2, 1::2] + px[1::2, 1::2])
        if maxs > 0 and max(px.shape[0], px.shape[1]) > maxs:
            sc = maxs / float(max(px.shape[0], px.shape[1]))
            nh, nw = max(1, int(px.shape[0] * sc)), max(1, int(px.shape[1] * sc))
            px = px[(np.arange(nh) * px.shape[0] // nh)][:, (np.arange(nw) * px.shape[1] // nw)]
        u8 = (np.clip(px, 0.0, 1.0) * 255.0 + 0.5).astype(np.uint8)[::-1]  # bottom-up -> top-down
        fn = "%03d_%s.png" % (len(self.textures), name)
        write_png(os.path.join(self.out, "textures", fn), u8)
        return self.add_texture(fn, name, srgb, normal, u8.shape[1], u8.shape[0])

    def add_texture(self, fn, name, srgb, normal, w, h):
        self.textures.append({"name": name, "file": "textures/" + fn, "srgb": bool(srgb), "normal": bool(normal),
                              "width": int(w), "height": int(h), "wrap": "repeat", "filter": "bilinear"})
        return len(self.textures) - 1

    # -- output -------------------------------------------------------------
    def write(self):
        for lib in bpy.data.libraries:
            p = bpy.path.abspath(lib.filepath)
            if p:
                self.dependencies.add(os.path.normpath(p))
        manifest = {
            "format": FORMAT_VERSION,
            "exporter": EXPORTER_VERSION,
            "blender": bpy.app.version_string,
            "file": bpy.data.filepath,
            "scene": self.scene.name,
            "viewLayer": self.view_layer.name,
            "frame": self.scene.frame_current,
            "unitScale": self.scene.unit_settings.scale_length,
            "nodes": self.nodes,
            "hierarchy": getattr(self, "hierarchy", []),
            "filtered": {"excluded": getattr(self, "excluded_count", 0), "empty": getattr(self, "empty_count", 0)},
            "meshes": self.meshes,
            "materials": self.materials,
            "textures": self.textures,
            "lights": self.lights,
            "cameras": self.cameras,
            "gnParams": self.gn_params,
            "dependencies": sorted(self.dependencies),
            "warnings": self.warnings,
            "scenes": [s.name for s in bpy.data.scenes],
        }
        self.bin.write(os.path.join(self.out, "data.bin"))
        with open(os.path.join(self.out, "manifest.json"), "w", encoding="utf-8") as f:
            json.dump(manifest, f, ensure_ascii=False, separators=(",", ":"))
        print("[BlendScene] exported %d nodes, %d meshes, %d materials, %d textures, %d lights, %d cameras, %d GN params"
              % (len(self.nodes), len(self.meshes), len(self.materials), len(self.textures), len(self.lights),
                 len(self.cameras), len(self.gn_params)))


def parse_args(argv):
    if "--" in argv:
        argv = argv[argv.index("--") + 1:]
    else:
        argv = []
    ap = argparse.ArgumentParser(prog="blendscene_export")
    ap.add_argument("--out", required=True)
    ap.add_argument("--options", default="")
    ap.add_argument("--overrides", default="")
    return ap.parse_args(argv)


def load_json(path):
    if path and os.path.isfile(path):
        with open(path, "r", encoding="utf-8-sig") as f:
            return json.load(f)
    return None


def main(argv=None):
    args = parse_args(sys.argv if argv is None else argv)
    os.makedirs(args.out, exist_ok=True)
    status_path = os.path.join(args.out, "status.json")
    try:
        if bpy.app.version < (4, 3, 0):
            raise RuntimeError("Blender %s is too old: 4.3+ required (5.3 recommended)" % bpy.app.version_string)
        ex = Exporter(args.out, load_json(args.options) or {})
        ex.run(load_json(args.overrides) or [])
        with open(status_path, "w") as f:
            json.dump({"ok": True}, f)
    except Exception as e:
        tb = traceback.format_exc()
        print(tb)
        with open(status_path, "w") as f:
            json.dump({"ok": False, "error": str(e), "traceback": tb}, f)
        raise


if __name__ == "__main__":
    main()
