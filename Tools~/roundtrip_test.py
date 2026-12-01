"""
Round-trip test for the Unity -> Blender direction, without Unity:
  1. original.blend --(blendscene_export.py)--> Unity-space manifest (what the importer reads)
  2. convert it to the Unity->Blender manifest (same data the C# exporter writes: Unity material
     and light semantics, URP intensities)
  3. --(blendscene_unity_to_blend.py)--> rebuilt.blend (+ FBX)
  4. compare rebuilt.blend with original.blend in world space.

Usage (bpy module or blender -b --python ... --):
  python roundtrip_test.py ORIGINAL.blend WORKDIR [--gn-threshold N]
"""
import sys, os, json, math, shutil, runpy
import numpy as np

argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else sys.argv[1:]
fbx_preset = argv[argv.index("--fbx-preset") + 1] if "--fbx-preset" in argv else "dcc"
src_blend, work = os.path.abspath(argv[0]), os.path.abspath(argv[1])
gn_threshold = int(argv[argv.index("--gn-threshold") + 1]) if "--gn-threshold" in argv else 500
here = os.path.dirname(os.path.abspath(__file__))
scripts = os.path.join(here, "..", "BlenderScripts~")

import bpy

shutil.rmtree(work, ignore_errors=True)
os.makedirs(work)
exp_dir = os.path.join(work, "to_unity")
# 1. Blender -> Unity space
bpy.ops.wm.open_mainfile(filepath=src_blend)
sys.argv = ["blender", "--", "--out", exp_dir]
runpy.run_path(os.path.join(scripts, "blendscene_export.py"), run_name="__main__")

# 2. Convert semantics to the Unity -> Blender manifest
m = json.load(open(os.path.join(exp_dir, "manifest.json")))
PI = math.pi
lights = []
for d in m["lights"]:
    t = d["type"]
    u = {"name": d["name"], "color": d["color"], "shadows": d["shadows"], "unit": "unitless", "range": d.get("range", 0)}
    if t == "SUN":
        u["type"], u["intensity"] = "Directional", d["power"] / PI
    elif t == "SPOT":
        u["type"], u["intensity"] = "Spot", d["power"] / (4 * PI * PI)
        u["spotAngle"] = d["spotAngle"]
        u["innerSpotAngle"] = d["spotAngle"] * (1 - d["spotBlend"])
    elif t == "AREA":
        disc = d["shape"] in ("DISK", "ELLIPSE")
        u["type"] = "Disc" if disc else "Rectangle"
        u["areaSize"] = [d["size"][0] / 2, d["size"][0] / 2] if disc else d["size"]
        a = PI * (d["size"][0] / 2) ** 2 if disc else d["size"][0] * d["size"][1]
        u["intensity"] = d["power"] / (PI * PI * a)
    else:
        u["type"], u["intensity"] = "Point", d["power"] / (4 * PI * PI)
    lights.append(u)
mats = []
for d in m["materials"]:
    u = {"name": d["name"], "shader": "Universal Render Pipeline/Lit", "baseColor": d["baseColor"], "metallic": d["metallic"],
         "smoothness": 1 - d["roughness"], "maps": d["maps"], "emission": d["emission"], "normalScale": d.get("normalScale", 1),
         "blend": d["blend"], "alphaCutoff": d.get("alphaCutoff", 0.5), "doubleSided": d["doubleSided"],
         "smoothnessSource": "mask_alpha" if "mask" in d["maps"] else "none"}
    if "vertexColor" in d:
        u["vertexColor"] = True
        u["vertexColorLayer"] = d["vertexColor"] or "Col"
    mats.append(u)
cams = []
for d in m["cameras"]:
    cams.append({"name": d["name"], "physical": d["projection"] == "persp", "orthographic": d["projection"] == "ortho",
                 "orthoSize": d["orthoSize"], "focalLength": d["focalLength"], "sensor": d["sensor"],
                 "gateFit": "Vertical" if d["gateFit"] == "VERTICAL" else "Horizontal",
                 "lensShift": [d["shift"][0] * max(d["sensor"]) / d["sensor"][0], d["shift"][1] * max(d["sensor"]) / d["sensor"][1]],
                 "near": d["near"], "far": d["far"], "aspect": d["aspect"], "fieldOfView": d["verticalFov"]})
for n in m["nodes"]:
    n.pop("splines", None)
# Prefab path (what the C# exporter does for prefab instances without overrides): nodes whose content is
# a set of single mesh instances become Collection Instances of a shared collection.
from mathutils import Matrix as _M
collections, ckeys = [], {}
data = open(os.path.join(exp_dir, "data.bin"), "rb").read()
for n in m["nodes"]:
    gs = n.get("instances", [])
    if not gs or any(g["kind"] != "mesh" or g["count"] != 1 for g in gs):
        continue
    nodes, key = [], []
    for g in gs:
        mt = np.frombuffer(data, np.float32, 16, g["matrices"][0]).reshape(4, 4)
        t, q, sc = _M(mt.astype(float).tolist()).decompose()
        nodes.append({"name": m["meshes"][g["mesh"]]["name"], "parent": -1, "t": list(t), "r": [q.x, q.y, q.z, q.w],
                      "s": list(sc), "mesh": g["mesh"], "materials": g["materials"], "active": True})
        key.append((g["mesh"], tuple(g["materials"]), mt.round(5).tobytes()))
    key = tuple(key)
    if key not in ckeys:
        ckeys[key] = len(collections)
        collections.append({"name": "Prefab_" + nodes[0]["name"], "nodes": nodes})
    n["collection"] = ckeys[key]
    del n["instances"]
m["collections"] = collections
print("prefab collections:", [c["name"] for c in collections])
m.update({"direction": "unity-to-blender", "lights": lights, "materials": mats, "cameras": cams, "rootName": "RoundTrip"})
json.dump(m, open(os.path.join(exp_dir, "manifest.json"), "w"))
json.dump({"gnInstanceThreshold": gn_threshold}, open(os.path.join(work, "opt.json"), "w"))

# 3. Unity -> Blender
out_blend = os.path.join(work, "rebuilt.blend")
out_fbx = os.path.join(work, "rebuilt.fbx")
sys.argv = ["blender", "--", "--in", exp_dir, "--blend", out_blend, "--fbx", out_fbx, "--fbx-preset", fbx_preset,
            "--options", os.path.join(work, "opt.json")]
runpy.run_path(os.path.join(scripts, "blendscene_unity_to_blend.py"), run_name="__main__")
status = json.load(open(os.path.join(exp_dir, "status.json")))


# 4. Compare
def world_points(dg, names=None, coll_filter=None):
    """Realized world-space vertex positions for every mesh instance (objects + instances)."""
    res = {}
    for inst in dg.object_instances:
        ob = inst.object
        if ob.type != "MESH":
            continue
        top = inst.parent.original if inst.is_instance and inst.parent else ob.original
        name = top.name
        me = ob.data
        if me is None or len(me.vertices) == 0:
            continue
        co = np.empty(len(me.vertices) * 3, np.float32)
        me.vertices.foreach_get("co", co)
        co = co.reshape(-1, 3).astype(float)
        mw = np.array(inst.matrix_world)
        w = (mw[:3, :3] @ co.T).T + mw[:3, 3]
        res.setdefault(name, []).append(w)
    return {k: np.unique(np.round(np.concatenate(v), 3), axis=0) for k, v in res.items()}


def snapshot(path):
    bpy.ops.wm.open_mainfile(filepath=path)
    dg = bpy.context.evaluated_depsgraph_get()
    pts = world_points(dg)
    lights = {o.name: (np.array(o.matrix_world)[:3, :3] @ [0, 0, -1], o.data.energy, o.data.type, np.array(o.matrix_world)[:3, 3])
              for o in bpy.context.scene.objects if o.type == "LIGHT"}
    cams = {o.name: (np.array(o.matrix_world)[:3, :3] @ [0, 0, -1], np.array(o.matrix_world)[:3, :3] @ [0, 1, 0], o.data.lens, o.data.type)
            for o in bpy.context.scene.objects if o.type == "CAMERA"}
    meshes = {o.name: o.data.name for o in bpy.context.scene.objects if o.type == "MESH"}
    return pts, lights, cams, meshes


a_pts, a_lights, a_cams, a_meshes = snapshot(src_blend)
b_pts, b_lights, b_cams, b_meshes = snapshot(out_blend)
errors, checked = [], 0


def union(d):
    return np.unique(np.concatenate(list(d.values())), axis=0) if d else np.zeros((0, 3))


# every realized world-space vertex of the original must exist in the rebuilt scene and vice versa
ua, ub = union(a_pts), union(b_pts)
checked += 1
if ua.shape != ub.shape or np.abs(ua - ub).max() > 3e-3:
    errors.append("scene geometry differs: %s vs %s points" % (ua.shape, ub.shape))
# plain mesh objects must match one by one
bpy.ops.wm.open_mainfile(filepath=src_blend)
instancers = {i.parent.original.name for i in bpy.context.evaluated_depsgraph_get().object_instances if i.is_instance and i.parent}
for name in a_meshes:
    if name in instancers or name not in a_pts or name not in b_pts or name not in b_meshes:
        continue
    checked += 1
    p, q = a_pts[name], b_pts[name]
    if p.shape != q.shape or np.abs(p - q).max() > 3e-3:
        errors.append("object geometry differs: %s %s vs %s" % (name, p.shape, q.shape))
for name, (d, e, t, pos) in a_lights.items():
    checked += 1
    o = b_lights.get(name)
    if o is None:
        errors.append("missing light " + name)
        continue
    rel = abs(o[1] - e) / max(e, 1e-6)
    if np.abs(o[0] / np.linalg.norm(o[0]) - d / np.linalg.norm(d)).max() > 1e-3 or rel > 1e-3 or np.abs(o[3] - pos).max() > 1e-3:
        errors.append("light differs: %s energy %.3f vs %.3f" % (name, e, o[1]))
for name, (f, up, lens, t) in a_cams.items():
    checked += 1
    o = b_cams.get(name)
    if o is None or np.abs(o[0] - f).max() > 1e-3 or np.abs(o[1] - up).max() > 1e-3 or abs(o[2] - lens) > 1e-3:
        errors.append("camera differs: " + name)

# instancing must survive: objects sharing a Unity mesh share one Blender mesh
shared = {}
for ob, me in b_meshes.items():
    shared.setdefault(me, []).append(ob)
print("shared meshes (linked duplicates):", {k: v for k, v in shared.items() if len(v) > 1})

# FBX: re-import into an empty scene and compare against the original
bpy.ops.wm.read_factory_settings(use_empty=True)
bpy.ops.import_scene.fbx(filepath=out_fbx)
dg = bpy.context.evaluated_depsgraph_get()
fbx_all = np.unique(np.concatenate([v for v in world_points(dg).values()]), axis=0)
orig_all = np.unique(np.concatenate([v for v in a_pts.values()]), axis=0)
fbx_meshes = len({o.data.name for o in bpy.context.scene.objects if o.type == "MESH"})
fbx_objs = len([o for o in bpy.context.scene.objects if o.type == "MESH"])
checked += 1
missing = 0
if len(fbx_all) and len(orig_all):
    from mathutils.kdtree import KDTree
    kd = KDTree(len(fbx_all))
    for i, p in enumerate(fbx_all):
        kd.insert(p, i)
    kd.balance()
    missing = sum(1 for p in orig_all if kd.find(p)[2] > 3e-3)
if missing:
    errors.append("FBX: %d of %d original world points not found" % (missing, len(orig_all)))
print("FBX: %d mesh objects using %d mesh datablocks" % (fbx_objs, fbx_meshes))
print("builder stats:", status.get("stats"), "warnings:", status.get("warnings"))
print("checked", checked, "errors", len(errors))
for e in errors:
    print("  FAIL", e)
sys.exit(1 if errors else 0)
