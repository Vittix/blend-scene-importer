"""Builds a test .blend exercising modifiers, GN (params, instances, attributes, curves), lights, cameras, materials."""
import bpy, sys, math
import numpy as np

out = sys.argv[sys.argv.index("--") + 1]
bpy.ops.wm.read_factory_settings(use_empty=True)
scene = bpy.context.scene
scene.render.resolution_x, scene.render.resolution_y = 1920, 1080

# --- textures (generated, then packed as PNG) ---
def make_img(name, w, h, fn, colorspace="sRGB"):
    img = bpy.data.images.new(name, w, h, alpha=True)
    yy, xx = np.mgrid[0:h, 0:w]
    img.colorspace_settings.name = colorspace
    px = fn(xx / w, yy / h).astype(np.float32)
    img.pixels.foreach_set(px.ravel())
    import os
    os.makedirs(os.path.join(os.path.dirname(out), "tex")+"", exist_ok=True)
    img.filepath_raw = os.path.join(os.path.dirname(out), "tex", "%s.png" % name)
    img.file_format = "PNG"
    img.save()
    img.source = "FILE"
    img.reload()
    if name == "Rough":
        img.pack()
    return img

checker = make_img("Checker", 64, 64, lambda x, y: np.stack([((x*8).astype(int)+(y*8).astype(int)) % 2, y, x, np.ones_like(x)], -1))
rough = make_img("Rough", 32, 32, lambda x, y: np.stack([x, x, x, np.ones_like(x)], -1), "Non-Color")
metal = make_img("Metal", 64, 64, lambda x, y: np.stack([y, y, y, np.ones_like(x)], -1), "Non-Color")
nrm = make_img("Normal", 32, 32, lambda x, y: np.stack([0.5+0*x, 0.5+0*x, 1+0*x, 1+0*x], -1), "Non-Color")

# --- material: principled with textures ---
mat = bpy.data.materials.new("Painted")
mat.use_nodes = True
nt = mat.node_tree
bsdf = nt.nodes["Principled BSDF"]
t1 = nt.nodes.new("ShaderNodeTexImage"); t1.image = checker
t2 = nt.nodes.new("ShaderNodeTexImage"); t2.image = rough
t3 = nt.nodes.new("ShaderNodeTexImage"); t3.image = metal
sep = nt.nodes.new("ShaderNodeSeparateColor")
t4 = nt.nodes.new("ShaderNodeTexImage"); t4.image = nrm
nm = nt.nodes.new("ShaderNodeNormalMap"); nm.inputs["Strength"].default_value = 0.7
nt.links.new(t1.outputs["Color"], bsdf.inputs["Base Color"])
nt.links.new(t2.outputs["Color"], bsdf.inputs["Roughness"])
nt.links.new(t3.outputs["Color"], sep.inputs[0]); nt.links.new(sep.outputs["Green"], bsdf.inputs["Metallic"])
nt.links.new(t4.outputs["Color"], nm.inputs["Color"]); nt.links.new(nm.outputs[0], bsdf.inputs["Normal"])
bsdf.inputs["Emission Color"].default_value = (1, 0.2, 0, 1); bsdf.inputs["Emission Strength"].default_value = 2

red = bpy.data.materials.new("Red"); red.use_nodes = True
red.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.8, 0.05, 0.05, 1)
glass = bpy.data.materials.new("Glass"); glass.use_nodes = True
glass.node_tree.nodes["Principled BSDF"].inputs["Alpha"].default_value = 0.3
glass.surface_render_method = "BLENDED"

# --- cube with modifiers + 2 materials ---
bpy.ops.mesh.primitive_cube_add(size=2, location=(0, 0, 1))
cube = bpy.context.object; cube.name = "ModCube"
cube.data.materials.append(mat); cube.data.materials.append(red)
for i, p in enumerate(cube.data.polygons):
    p.material_index = i % 2
cube.modifiers.new("Bevel", "BEVEL").width = 0.1
sub = cube.modifiers.new("Subd", "SUBSURF"); sub.levels = 1; sub.render_levels = 2
cube["unity_tag"] = "Prop"; cube["health"] = 100
cube.rotation_euler = (0, 0, math.radians(30))

# shared mesh instances (linked duplicates)
for i in range(2):
    bpy.ops.mesh.primitive_ico_sphere_add(radius=0.5, location=(4 + i * 1.5, 0, 0.5)) if i == 0 else None
ico = bpy.context.object; ico.name = "Ico"
ico.data.materials.append(glass)
dup = ico.copy(); dup.name = "IcoLinked"; dup.location = (6, 0, 0.5); scene.collection.objects.link(dup)

# --- GN scatter with exposed params + named attribute ---
bpy.ops.mesh.primitive_grid_add(x_subdivisions=5, y_subdivisions=5, size=6, location=(0, -8, 0))
grid = bpy.context.object; grid.name = "Scatter"
grid.data.materials.append(red)
ng = bpy.data.node_groups.new("ScatterGN", "GeometryNodeTree")
ng.interface.new_socket("Geometry", in_out="INPUT", socket_type="NodeSocketGeometry")
s = ng.interface.new_socket("Scale", in_out="INPUT", socket_type="NodeSocketFloat"); s.default_value = 0.3; s.min_value = 0.01; s.max_value = 2
c = ng.interface.new_socket("Count", in_out="INPUT", socket_type="NodeSocketInt"); c.default_value = 50; c.min_value = 1; c.max_value = 5000
b = ng.interface.new_socket("Realize", in_out="INPUT", socket_type="NodeSocketBool"); b.default_value = False
ng.interface.new_socket("Offset", in_out="INPUT", socket_type="NodeSocketVector")
ng.interface.new_socket("Tint", in_out="INPUT", socket_type="NodeSocketColor")
ng.interface.new_socket("Geometry", in_out="OUTPUT", socket_type="NodeSocketGeometry")
N, L = ng.nodes, ng.links
gi = N.new("NodeGroupInput"); go = N.new("NodeGroupOutput")
dist = N.new("GeometryNodeDistributePointsOnFaces"); dist.distribute_method = "RANDOM"
cone = N.new("GeometryNodeMeshCone")
setmat = N.new("GeometryNodeSetMaterial"); setmat.inputs["Material"].default_value = glass
iop = N.new("GeometryNodeInstanceOnPoints")
oi = N.new("GeometryNodeObjectInfo"); oi.inputs["Object"].default_value = ico; oi.inputs["As Instance"].default_value = True
iop2 = N.new("GeometryNodeInstanceOnPoints")
pts2 = N.new("GeometryNodePoints"); pts2.inputs["Count"].default_value = 3
join = N.new("GeometryNodeJoinGeometry")
pos = N.new("GeometryNodeInputPosition")
sna = N.new("GeometryNodeStoreNamedAttribute"); sna.data_type = "FLOAT"; sna.domain = "POINT"; sna.inputs["Name"].default_value = "height"
sepxyz = N.new("ShaderNodeSeparateXYZ")
spiral = N.new("GeometryNodeCurveSpiral")
L.new(gi.outputs["Geometry"], dist.inputs["Mesh"])
L.new(gi.outputs["Count"], dist.inputs["Density"])
L.new(dist.outputs["Points"], iop.inputs["Points"])
L.new(cone.outputs["Mesh"], setmat.inputs["Geometry"]); L.new(setmat.outputs[0], iop.inputs["Instance"])
L.new(gi.outputs["Scale"], iop.inputs["Scale"])
L.new(pts2.outputs[0], iop2.inputs["Points"]); L.new(oi.outputs["Geometry"], iop2.inputs["Instance"])
L.new(gi.outputs["Geometry"], sna.inputs["Geometry"])
L.new(pos.outputs[0], sepxyz.inputs[0]); L.new(sepxyz.outputs["X"], sna.inputs["Value"])
for src in (sna.outputs[0], iop.outputs[0], iop2.outputs[0], spiral.outputs[0]):
    L.new(src, join.inputs[0])
L.new(join.outputs[0], go.inputs[0])
mod = grid.modifiers.new("GN", "NODES"); mod.node_group = ng

# --- collection instance ---
coll = bpy.data.collections.new("Props"); scene.collection.children.link(coll)
bpy.ops.mesh.primitive_cylinder_add(radius=0.3, depth=1, location=(0, 0, 0.5))
cyl = bpy.context.object; cyl.name = "Pillar"
for cc in cyl.users_collection: cc.objects.unlink(cyl)
coll.objects.link(cyl)
bpy.context.view_layer.layer_collection.children["Props"].exclude = True
for i in range(3):
    e = bpy.data.objects.new("PropInst%d" % i, None); e.instance_type = "COLLECTION"; e.instance_collection = coll
    e.location = (-6, i * 2, 0); scene.collection.objects.link(e)

# --- curves ---
bpy.ops.curve.primitive_bezier_circle_add(radius=2, location=(8, 6, 1)); bpy.context.object.name = "Path"
bpy.ops.curve.primitive_nurbs_path_add(location=(8, -6, 1)); bpy.context.object.name = "NurbsPath"
bpy.ops.curve.primitive_bezier_curve_add(location=(-8, -6, 1)); t = bpy.context.object; t.name = "Tube"; t.data.bevel_depth = 0.1

# --- lights ---
def light(name, kind, loc, rot=(0, 0, 0), **kw):
    ld = bpy.data.lights.new(name, kind)
    for k, v in kw.items(): setattr(ld, k, v)
    ob = bpy.data.objects.new(name, ld); ob.location = loc; ob.rotation_euler = rot
    scene.collection.objects.link(ob); return ob
light("Sun", "SUN", (0, 0, 10), (math.radians(45), 0, math.radians(30)), energy=4)
light("Point", "POINT", (2, 2, 3), energy=1000, color=(1, 0.8, 0.6))
light("Spot", "SPOT", (-3, 3, 4), (math.radians(60), 0, 0), energy=800, spot_size=math.radians(50), spot_blend=0.3)
a = light("Area", "AREA", (0, 4, 3), (math.radians(90), 0, 0), energy=200, shape="RECTANGLE", size=2, size_y=1)
warm = light("Warm", "POINT", (0, 0, 2), energy=100); warm.data.use_temperature = True; warm.data.temperature = 3000
warm.parent = cube

# --- camera ---
cd = bpy.data.cameras.new("Cam"); cd.lens = 35
cam = bpy.data.objects.new("Camera", cd); cam.location = (10, -10, 7); cam.rotation_euler = (math.radians(63), 0, math.radians(46))
scene.collection.objects.link(cam); scene.camera = cam
child = bpy.data.objects.new("CamChild", None); child.parent = cam; child.location = (0, 0, -2); scene.collection.objects.link(child)

hidden = bpy.data.objects.new("HiddenEmpty", None); scene.collection.objects.link(hidden); hidden.hide_set(True)
bpy.ops.wm.save_as_mainfile(filepath=out)
print("saved", out)

# --- replica of the production trim-sheet material: Image(Closest) x Color Attribute (Vector Math multiply)
bpy.ops.wm.open_mainfile(filepath=out)
scene = bpy.context.scene
trim = bpy.data.materials.new("M_TrimSheet_Replica"); trim.use_nodes = True
nt = trim.node_tree; b = nt.nodes["Principled BSDF"]
ti = nt.nodes.new("ShaderNodeTexImage"); ti.image = bpy.data.images["Checker"]; ti.interpolation = "Closest"
vc = nt.nodes.new("ShaderNodeVertexColor"); vc.layer_name = "Col"
vm = nt.nodes.new("ShaderNodeVectorMath"); vm.operation = "MULTIPLY"
nt.links.new(ti.outputs["Color"], vm.inputs[0]); nt.links.new(vc.outputs["Color"], vm.inputs[1]); nt.links.new(vm.outputs[0], b.inputs["Base Color"])
nt.links.new(ti.outputs["Color"], b.inputs["Emission Color"]); b.inputs["Emission Strength"].default_value = 2.5
trim.use_backface_culling = True
bpy.ops.mesh.primitive_plane_add(size=2, location=(0, 8, 0))
pl = bpy.context.object; pl.name = "VCPlane"; pl.data.materials.append(trim)
ca = pl.data.color_attributes.new("Col", "BYTE_COLOR", "CORNER")
for i, d in enumerate(ca.data): d.color = (i % 2, 0.5, 1 - i % 2, 1)
pl.data.color_attributes.new("Other", "FLOAT_COLOR", "POINT")
bpy.ops.wm.save_as_mainfile(filepath=out)
