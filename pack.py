"""Builds the viewer and packs the add-on: python pack.py  (needs the .NET SDK). The results are in dist/."""
import os, re, shutil, subprocess, zipfile
root = os.path.dirname(os.path.abspath(__file__))
subprocess.run(["dotnet", "build", os.path.join(root, "viewer"), "-c", "Release", "-v", "q", "--nologo"], check=True)
exe, src, dist = os.path.join(root, "viewer", "bin", "Release", "net48", "RenderViewer.exe"), os.path.join(root, "addon", "render_viewer"), os.path.join(root, "dist")
version = re.search(r'^version = "(.+)"', open(os.path.join(src, "blender_manifest.toml"), encoding="utf8").read(), re.M)[1]
os.makedirs(dist, exist_ok=True)
with zipfile.ZipFile(os.path.join(dist, "render_viewer-%s.zip" % version), "w", zipfile.ZIP_DEFLATED) as z:
    for n in ("__init__.py", "blender_manifest.toml"):
        z.write(os.path.join(src, n), n)
    z.write(exe, "bin/RenderViewer.exe")
    z.write(os.path.join(root, "LICENSE"), "LICENSE")
shutil.copy(exe, os.path.join(dist, "RenderViewer.exe"))
print(os.listdir(dist))
