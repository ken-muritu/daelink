# Daelink hero sculpture: a portrait phone frame linked through a landscape screen frame, brushed brass.
# Run: blender -b -P link.py -- <out.png> <size> [angle_deg]
import bpy, sys, math
argv = sys.argv[sys.argv.index("--")+1:]
out, size = argv[0], int(argv[1]); ang = float(argv[2]) if len(argv) > 2 else 0.0
bpy.ops.wm.read_factory_settings(use_empty=True)
sc = bpy.context.scene

def rrect(name, w, h, r, thick):
    cu = bpy.data.curves.new(name, "CURVE"); cu.dimensions = "3D"
    cu.bevel_depth = thick; cu.bevel_resolution = 10; cu.resolution_u = 24
    sp = cu.splines.new("POLY")
    pts = []
    for cx, cy, a0 in [(w/2-r, h/2-r, 0), (-w/2+r, h/2-r, 90), (-w/2+r, -h/2+r, 180), (w/2-r, -h/2+r, 270)]:
        for k in range(13):
            a = math.radians(a0 + 90*k/12)
            pts.append((cx + r*math.cos(a), cy + r*math.sin(a)))
    sp.points.add(len(pts)-1)
    for p_, (x, y) in zip(sp.points, pts): p_.co = (x, y, 0, 1)
    sp.use_cyclic_u = True
    ob = bpy.data.objects.new(name, cu); sc.collection.objects.link(ob); return ob

brass = bpy.data.materials.new("brass"); brass.use_nodes = True
b = brass.node_tree.nodes["Principled BSDF"]
b.inputs["Base Color"].default_value = (0.86, 0.62, 0.30, 1)
b.inputs["Metallic"].default_value = 1.0; b.inputs["Roughness"].default_value = 0.24
b.inputs["Anisotropic"].default_value = 0.5
ivory = bpy.data.materials.new("ivory"); ivory.use_nodes = True
v = ivory.node_tree.nodes["Principled BSDF"]
v.inputs["Base Color"].default_value = (0.93, 0.90, 0.85, 1)
v.inputs["Metallic"].default_value = 0.6; v.inputs["Roughness"].default_value = 0.32

phone = rrect("phone", 1.0, 2.05, 0.26, 0.085); phone.data.materials.append(brass)
screen = rrect("screen", 2.3, 1.45, 0.16, 0.085); screen.data.materials.append(ivory)
# chain links: phone stands in the XZ plane, screen in the YZ plane, each passing through the other's opening
rig = bpy.data.objects.new("rig", None); sc.collection.objects.link(rig)
phone.rotation_euler = (math.radians(90), 0, 0); phone.location = (0, 0, 0.35)
screen.rotation_euler = (math.radians(90), 0, math.radians(90)); screen.location = (0.15, 0, -0.42)
for o in (phone, screen): o.parent = rig
rig.rotation_euler = (math.radians(-8), math.radians(10), math.radians(-38 + ang))
# camera + lights
cam = bpy.data.objects.new("cam", bpy.data.cameras.new("cam")); sc.collection.objects.link(cam)
cam.location = (0.4, -6.4, 1.5); cam.data.lens = 62
tr = cam.constraints.new("TRACK_TO"); tgt = bpy.data.objects.new("t", None); sc.collection.objects.link(tgt)
tgt.location = (0, 0, -0.05); tr.target = tgt
sc.camera = cam
def area(loc, energy, sz, col=(1, 1, 1)):
    l = bpy.data.lights.new("L", "AREA"); l.energy = energy; l.size = sz; l.color = col
    o = bpy.data.objects.new("L", l); o.location = loc; sc.collection.objects.link(o)
    c = o.constraints.new("TRACK_TO"); c.target = tgt
area((-4, -3, 4), 900, 4, (1, 0.93, 0.85))
area((4.5, -2, 1), 500, 3, (0.75, 0.82, 1.0))
area((0, 4, 3), 700, 5)
w = bpy.data.worlds.new("w"); sc.world = w; w.use_nodes = True
w.node_tree.nodes["Background"].inputs[0].default_value = (0.05, 0.07, 0.12, 1)
w.node_tree.nodes["Background"].inputs[1].default_value = 0.6

sc.render.engine = "CYCLES"; sc.cycles.samples = 96; sc.cycles.use_denoising = True; sc.cycles.device = "CPU"
sc.render.film_transparent = True
sc.render.resolution_x = sc.render.resolution_y = size
sc.render.image_settings.file_format = "PNG"; sc.render.image_settings.color_mode = "RGBA"
sc.view_settings.view_transform = "AgX"; sc.view_settings.look = "AgX - Medium High Contrast"
sc.render.filepath = out
bpy.ops.render.render(write_still=True)
