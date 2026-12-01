"""Validates an export against Blender ground truth (world space, Unity convention)."""
import sys, json, os
import numpy as np
import bpy
from mathutils import Matrix, Quaternion, Vector

argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else sys.argv[1:]
blend, out = argv[0], argv[1]
bpy.ops.wm.open_mainfile(filepath=blend)
m = json.load(open(os.path.join(out, "manifest.json")))
data = open(os.path.join(out, "data.bin"), "rb").read()
C = np.array([[-1, 0, 0], [0, 0, 1], [0, -1, 0]], float)


def buf(ref, dtype, comp):
    a = np.frombuffer(data, dtype, count=ref[1] // np.dtype(dtype).itemsize, offset=ref[0])
    return a.reshape(-1, comp) if comp > 1 else a


def trs(n):
    t, r, s = n["t"], n["r"], n["s"]
    q = Quaternion((r[3], r[0], r[1], r[2]))
    M = np.eye(4)
    M[:3, :3] = np.array(q.to_matrix()) @ np.diag(s)
    M[:3, 3] = t
    return M


world = []
for n in m["nodes"]:
    W = trs(n)
    if n["parent"] >= 0:
        W = world[n["parent"]] @ W
    world.append(W)

dg = bpy.context.evaluated_depsgraph_get()
errors = 0
checked = 0


def check(name, a, b, tol=1e-3):
    global errors, checked
    checked += 1
    d = np.max(np.abs(np.asarray(a) - np.asarray(b))) if np.size(a) else 0
    if not np.isfinite(d) or d > tol:
        errors += 1
        print("  FAIL", name, "maxdiff", d)


def mesh_world_points(mi, W):
    me = m["meshes"][mi]
    p = buf(me["streams"]["position"]["data"], np.float32, 3).astype(float)
    return (W[:3, :3] @ p.T).T + W[:3, 3]


def key(pts):
    return np.unique(np.round(pts, 3), axis=0)


for i, n in enumerate(m["nodes"]):
    ob = bpy.data.objects[n["name"]]
    ev = ob.evaluated_get(dg)
    mw = np.array(ev.matrix_world)
    # position of origin
    check(n["name"] + " origin", world[i][:3, 3], C @ mw[:3, 3])
    if "mesh" in n:
        gs = ev.evaluated_geometry()
        vb = np.array([mw @ np.append(v.co, 1) for v in gs.mesh.vertices])[:, :3]
        exp_pts = key((C @ vb.T).T)
        got = key(mesh_world_points(n["mesh"], world[i]))
        check(n["name"] + " vertices", exp_pts.shape, got.shape, 0)
        if exp_pts.shape == got.shape:
            check(n["name"] + " vertex positions", exp_pts, got, 2e-3)
        # winding: unity triangles must be clockwise seen from the normal side
        me = m["meshes"][n["mesh"]]
        idx = buf(me["indices"], np.uint16 if me["indexFormat"] == 16 else np.uint32, 1).reshape(-1, 3)
        p = buf(me["streams"]["position"]["data"], np.float32, 3).astype(float)
        nr = buf(me["streams"]["normal"]["data"], np.float32, 3).astype(float)
        a, b, c = p[idx[:, 0]], p[idx[:, 1]], p[idx[:, 2]]
        fn = np.cross(b - a, c - a)  # left-handed: clockwise => cross points opposite to normal in RH math
        dots = np.einsum("ij,ij->i", fn, nr[idx[:, 0]])
        frac = np.mean(dots > 0)  # Unity built-in Quad: cross(b-a, c-a) is aligned with the normal
        checked += 1
        if frac < 0.95:
            errors += 1
            print("  FAIL winding", n["name"], frac)
        if "tangent" in me["streams"]:
            t = buf(me["streams"]["tangent"]["data"], np.float32, 4)
            orth = np.abs(np.einsum("ij,ij->i", t[:, :3], nr)).max()
            check(n["name"] + " tangent orthogonal", orth, 0, 0.05)
    if n["type"] in ("LIGHT", "CAMERA"):
        fwd_b = mw[:3, :3] @ np.array([0, 0, -1.0])
        up_b = mw[:3, :3] @ np.array([0, 1.0, 0])
        fwd_u = world[i][:3, :3] @ np.array([0, 0, 1.0])
        up_u = world[i][:3, :3] @ np.array([0, 1.0, 0])
        check(n["name"] + " forward", fwd_u / np.linalg.norm(fwd_u), (C @ fwd_b) / np.linalg.norm(fwd_b))
        check(n["name"] + " up", up_u / np.linalg.norm(up_u), (C @ up_b) / np.linalg.norm(up_b))
    if "instances" in n:
        got = []
        for g in n["instances"]:
            mats = buf(g["matrices"], np.float32, 16).reshape(-1, 4, 4).astype(float)
            if g["kind"] == "mesh":
                p = buf(m["meshes"][g["mesh"]]["streams"]["position"]["data"], np.float32, 3).astype(float)
                for M in mats:
                    W = world[i] @ M
                    got.append((W[:3, :3] @ p.T).T + W[:3, 3])
        got = np.concatenate(got) if got else np.zeros((0, 3))
        # ground truth: realized instances from the depsgraph
        exp = []
        for inst in dg.object_instances:
            if inst.is_instance and inst.parent and inst.parent.original == ob:
                o = inst.object
                if o.type == "MESH":
                    gs2 = o.evaluated_geometry() if hasattr(o, "evaluated_geometry") else None
                    me2 = o.data
                    mwi = np.array(inst.matrix_world)
                    vb = np.array([mwi @ np.append(v.co, 1) for v in me2.vertices])[:, :3]
                    exp.append((C @ vb.T).T)
        exp = np.concatenate(exp) if exp else np.zeros((0, 3))
        ek, gk = key(exp), key(got)
        check(n["name"] + " instance point count", ek.shape, gk.shape, 0)
        if ek.shape == gk.shape:
            check(n["name"] + " instance positions", ek, gk, 3e-3)
    if "splines" in n:
        for s in n["splines"]:
            pts = buf(s["points"], np.float32, 3)
            ok = np.all(np.isfinite(pts))
            checked += 1
            if not ok:
                errors += 1
                print("  FAIL spline", n["name"])

# spline geometry check for legacy bezier
for i, n in enumerate(m["nodes"]):
    ob = bpy.data.objects[n["name"]]
    if ob.type == "CURVE" and "splines" in n:
        sp = ob.data.splines[0]
        if sp.type == "BEZIER":
            co = np.array([p.co for p in sp.bezier_points])
            hr = np.array([p.handle_right for p in sp.bezier_points])
            s0 = n["splines"][0]
            check(n["name"] + " bezier pts", buf(s0["points"], np.float32, 3), (C @ co.T).T)
            check(n["name"] + " bezier tout", buf(s0["tangentsOut"], np.float32, 3), (C @ (hr - co).T).T)

print("checked", checked, "errors", errors)
sys.exit(1 if errors else 0)
