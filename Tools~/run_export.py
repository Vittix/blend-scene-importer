import sys, bpy, runpy
argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else sys.argv[1:]
blend, out = argv[0], argv[1]
extra = argv[2:]
bpy.ops.wm.open_mainfile(filepath=blend)
sys.argv = ["blender", "--", "--out", out] + extra
import os
runpy.run_path(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "BlenderScripts~", "blendscene_export.py"), run_name="__main__")
