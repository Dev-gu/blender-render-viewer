# SPDX-License-Identifier: GPL-3.0-or-later
"""Render Viewer: opens a window that plays the finished pictures of an animation while it renders.

The window is a program of its own (bin/RenderViewer.exe), so playing pictures costs Blender nothing.
This add-on only writes down what is being rendered, in a small file which that program reads."""

import json
import os
import re
import shutil
import subprocess
import sys
import threading
import time

import bpy
from bpy.app.handlers import persistent

HERE = os.path.dirname(os.path.abspath(__file__))
PROGRAM = os.path.join(HERE, "bin", "RenderViewer.exe")
LOCK = threading.RLock()  # the render tells about written pictures from its own thread
NOW = {}  # what the file says
DONE = {"at": 0.}
VIDEO = {}  # how the previews of a render into a video file are going


def folder():
    return bpy.utils.extension_path_user(__package__, create=True)


def session_file():
    return os.path.join(folder(), "session_%d.json" % os.getpid())


def save():
    with LOCK:
        if not NOW:
            return
        path = NOW["file"]
        text = json.dumps({k: v for k, v in NOW.items() if k != "file"})
        try:
            with open(path + ".part", "w", encoding="utf8") as f:
                f.write(text)
            for _ in range(5):
                try:
                    os.replace(path + ".part", path)
                    break
                except PermissionError:  # being read right now
                    time.sleep(.01)
        except OSError as e:
            print("Render Viewer:", e)


def colours():
    """The theme in use, so that the window looks like the rest of Blender."""
    t = bpy.context.preferences.themes[0]
    u = t.user_interface
    rgb = lambda c: tuple(c)[:3]
    hexa = lambda c: "#%02X%02X%02X" % tuple(max(0, min(255, round(v * 255))) for v in c)
    out = {}
    for key, get in (
            ("Gap", lambda: u.editor_border),
            ("Header", lambda: t.image_editor.space.header),
            ("Editor", lambda: t.image_editor.space.back),
            ("Deep", lambda: u.wcol_text.inner),
            ("Widget", lambda: u.wcol_tool.inner),
            ("Accent", lambda: u.wcol_tool.inner_sel),
            ("Ink", lambda: u.wcol_tool.text)):
        try:
            out[key] = hexa(rgb(get()))
        except (AttributeError, TypeError):  # named differently in this version: the viewer has its own
            pass
    if "Ink" in out and "Editor" in out:
        mix = lambda i: (int(out["Ink"][i:i + 2], 16) * .65 + int(out["Editor"][i:i + 2], 16) * .35) / 255
        out["Soft"] = hexa((mix(1), mix(3), mix(5)))
    return out


def names(scene):
    """Folder of the pictures, and what stands before and after the number in their names."""
    a, b = (bpy.path.abspath(scene.render.frame_path(frame=f)) for f in (0, 88888888))
    d, a, b = os.path.normpath(os.path.dirname(a)), os.path.basename(a), os.path.basename(b)
    before = os.path.commonprefix((a, b))
    after = os.path.commonprefix((a[len(before):][::-1], b[len(before):][::-1]))[::-1]
    return d, before, after


def sound(scene):
    """The longest sound in the sequencer: its file, and the frame at which it begins."""
    ed = scene.sequence_editor
    row = [s for s in (getattr(ed, "strips_all", None) or getattr(ed, "sequences_all", ())) if s.type == "SOUND" and not s.mute and s.sound] if ed else []
    if not row:
        return None, 1.
    s = max(row, key=lambda q: q.frame_final_duration if hasattr(q, "frame_final_duration") else q.duration)
    at = next((float(getattr(s, k)) for k in ("frame_start", "content_start") if hasattr(s, k)), float(scene.frame_start))
    return os.path.normpath(bpy.path.abspath(s.sound.filepath)), at


def previews():
    """A video file cannot be read before it is finished, so its frames are also left here, as pictures of their own."""
    return os.path.join(folder(), "video_%d" % os.getpid())


def assembles(scene):
    """The scene only puts finished pictures together."""
    ed = scene.sequence_editor
    return bool(ed) and any(s.type == "IMAGE" for s in (getattr(ed, "strips_all", None) or getattr(ed, "sequences_all", ())))


def describe(scene, rendering):
    r = scene.render
    d, before, after = names(scene)
    output = os.path.normpath(bpy.path.abspath(r.frame_path(frame=scene.frame_start)))
    if r.is_movie_format:
        d, before, after = previews(), "frame_", ".png"
    wav, at = sound(scene)
    blend = os.path.splitext(os.path.basename(bpy.data.filepath))[0] or "Untitled"
    with LOCK:
        NOW.clear()
        NOW.update(file=session_file(), pid=os.getpid(), run=time.time(), rendering=rendering, animation=False, video=bool(r.is_movie_format),
                   attach=bool(prefs().attach), title="%s \u203a %s" % (blend, scene.name), window=bpy.app.translations.pgettext_iface("Image Editor"),
                   folder=d, prefix=before, suffix=after, width=r.resolution_x * r.resolution_percentage // 100, height=r.resolution_y * r.resolution_percentage // 100,
                   start=scene.frame_start, end=scene.frame_end, step=scene.frame_step,
                   fps=r.fps / r.fps_base, since=time.time() if r.is_movie_format else 0., sound=wav, sound_start=at, fresh=bool(r.use_overwrite or r.is_movie_format), colors=colours(),
                   preview=bool(r.is_movie_format), output=output, done=0, pace=0., failed=False)


def prefs():
    return bpy.context.preferences.addons[__package__].preferences


def launch():
    if not os.path.exists(PROGRAM):
        raise RuntimeError("The viewer program is missing. Please install the add-on again")
    flags = subprocess.DETACHED_PROCESS | subprocess.CREATE_NEW_PROCESS_GROUP | subprocess.BELOW_NORMAL_PRIORITY_CLASS
    subprocess.Popen([PROGRAM, "--session", session_file(), "--cache", os.path.join(folder(), "cache")], creationflags=flags, close_fds=True, cwd=HERE)


# ---- what the render tells -----------------------------------------------------------

def is_animation():
    for w in bpy.context.window_manager.windows:
        for o in getattr(w, "modal_operators", ()):
            if o.bl_idname == "RENDER_OT_render":
                return bool(o.properties.animation)
    return False


def animation_began():
    """An animation, not a single picture. When pictures are written over, those of an earlier render do not count."""
    with LOCK:
        if not NOW or NOW["animation"]:
            return False
        NOW["animation"] = True
        if NOW["fresh"]:
            NOW["since"] = NOW["run"] - 1
        if NOW["preview"]:
            VIDEO.clear()
            VIDEO.update(last=NOW["run"], gaps=[], free=0., told=0., waiting=[])
            try:
                empty(NOW["folder"])
                os.makedirs(NOW["folder"], exist_ok=True)
            except OSError as e:
                print("Render Viewer:", e)
    save()
    return True


def empty(d):
    """Takes away the previews of an earlier render. Only files this add-on and its viewer made."""
    if os.path.isdir(d):
        for n in os.listdir(d):
            if re.fullmatch(r"frame_\d+\.(png|jpg|jpg\.part)", n):
                os.remove(os.path.join(d, n))


def keep_frame(scene):
    """Leaves the frame that just went into the video as a picture for the viewer, which makes a small one of it.
    Saving may take a twentieth of the render's time at most: when frames are quick, some are left out."""
    now, frame = time.time(), scene.frame_current
    with LOCK:
        if not NOW or not NOW["preview"] or not NOW["rendering"]:
            return
        VIDEO["gaps"] = (VIDEO["gaps"] + [now - VIDEO["last"]])[-31:]
        VIDEO["last"] = now
        NOW["done"] += 1
        NOW["pace"] = sorted(VIDEO["gaps"])[len(VIDEO["gaps"]) // 2]
        path = os.path.join(NOW["folder"], "frame_%06d.png" % frame)
        last = frame + scene.frame_step > scene.frame_end
    if (now >= VIDEO["free"] or last) and not NOW["failed"]:
        # Nobody makes them small while the viewer is closed: then not too many are kept.
        if len(VIDEO["waiting"]) >= 300:
            VIDEO["waiting"] = [p for p in VIDEO["waiting"] if os.path.exists(p)]
        if len(VIDEO["waiting"]) < 300 and shutil.disk_usage(NOW["folder"]).free > 3 << 30:
            began = time.perf_counter()
            try:
                # Blender writes a PNG here when the scene's own format is a video. No setting of the scene is touched.
                bpy.data.images["Render Result"].save_render(path, scene=scene)
                VIDEO["waiting"].append(path)
            except (KeyError, RuntimeError, OSError) as e:
                print("Render Viewer:", e)
                NOW["failed"] = True
            VIDEO["free"] = time.time() + 19 * (time.perf_counter() - began)
    if last or NOW["failed"] or time.time() - VIDEO["told"] > 1:
        VIDEO["told"] = time.time()
        save()


@persistent
def on_init(scene, *_):
    try:
        # A video put together right after its pictures were rendered does not replace those pictures.
        if scene.render.is_movie_format and NOW and not NOW["video"] and time.time() - DONE["at"] < 60 and assembles(scene):
            return
        describe(scene, True)
        save()
    except Exception as e:  # never stand in the way of a render
        print("Render Viewer:", e)
        return
    if bpy.app.background:
        return
    run, tries = NOW["run"], [0]

    def look():
        """The render window opens a moment after the render has begun."""
        tries[0] += 1
        try:
            if not NOW or NOW["run"] != run or not NOW["rendering"]:
                return None
            if NOW["animation"] or is_animation():
                animation_began()
                if prefs().attach:
                    launch()
                return None
        except Exception as e:
            print("Render Viewer:", e)
            return None
        return .25 if tries[0] < 40 else 2.
    bpy.app.timers.register(look, first_interval=.3)


@persistent
def on_write(scene, *_):
    animation_began()  # single pictures are not written by the render itself
    try:
        if scene.render.is_movie_format:
            keep_frame(scene)
    except Exception as e:  # never stand in the way of a render
        print("Render Viewer:", e)


@persistent
def on_end(*_):
    with LOCK:
        if not NOW or not NOW["rendering"]:
            return
        NOW["rendering"] = False
        DONE["at"] = time.time()
    save()


# ---- what is seen in Blender ------------------------------------------------------------

class RENDER_OT_viewer(bpy.types.Operator):
    """Open the Render Viewer: the picture being rendered, and the finished ones as a video"""
    bl_idname = "render.open_render_viewer"
    bl_label = "Render Viewer"

    @classmethod
    def poll(cls, context):
        return sys.platform == "win32"

    def execute(self, context):
        try:
            s = context.scene
            same = NOW and NOW["preview"] and NOW["animation"] and s.render.is_movie_format and NOW["output"] == os.path.normpath(bpy.path.abspath(s.render.frame_path(frame=s.frame_start)))
            if not NOW or not NOW["rendering"] and not same:
                describe(context.scene, bpy.app.is_job_running("RENDER"))
            else:
                NOW["colors"] = colours()
            save()
            launch()
        except (RuntimeError, OSError) as e:
            self.report({"ERROR"}, str(e))
            return {"CANCELLED"}
        return {"FINISHED"}


class RenderViewerPreferences(bpy.types.AddonPreferences):
    bl_idname = __package__
    attach: bpy.props.BoolProperty(name="Attach to the Render Window", default=True,
                                   description="When an animation starts to render, open the viewer attached to Blender's render window")

    def draw(self, context):
        self.layout.prop(self, "attach")
        if context.preferences.view.render_display_type != "WINDOW":
            c = self.layout.column()
            c.label(text="Attaching and the live view need the render in its own window:", icon="INFO")
            c.prop(context.preferences.view, "render_display_type", text="Render In")


class RENDER_PT_viewer(bpy.types.Panel):
    bl_label = "Render Viewer"
    bl_space_type, bl_region_type, bl_context = "PROPERTIES", "WINDOW", "output"
    bl_options = {"DEFAULT_CLOSED"}

    def draw(self, context):
        self.layout.operator(RENDER_OT_viewer.bl_idname, text="Open Render Viewer", icon="RENDER_ANIMATION")
        self.layout.prop(prefs(), "attach")


def in_menu(self, context):
    self.layout.separator()
    self.layout.operator(RENDER_OT_viewer.bl_idname, icon="RENDER_ANIMATION")


def in_header(self, context):
    i = context.space_data.image
    if i and i.type == "RENDER_RESULT":
        self.layout.operator(RENDER_OT_viewer.bl_idname, text="", icon="RENDER_ANIMATION")


CLASSES = RENDER_OT_viewer, RenderViewerPreferences, RENDER_PT_viewer
HOOKS = ("render_init", on_init), ("render_write", on_write), ("render_complete", on_end), ("render_cancel", on_end)


def tidy():
    """Files of Blenders that are no longer there."""
    for n in os.listdir(folder()):
        if re.fullmatch(r"session_\d+\.json(\.part)?", n) and time.time() - os.path.getmtime(os.path.join(folder(), n)) > 7 * 86400:
            os.remove(os.path.join(folder(), n))
        d = os.path.join(folder(), n)
        if re.fullmatch(r"video_\d+", n) and d != previews() and time.time() - os.path.getmtime(d) > 3 * 86400:
            empty(d)
            os.rmdir(d)


def register():
    for c in CLASSES:
        bpy.utils.register_class(c)
    for k, f in HOOKS:
        getattr(bpy.app.handlers, k).append(f)
    bpy.types.TOPBAR_MT_render.append(in_menu)
    bpy.types.IMAGE_HT_header.append(in_header)
    try:
        tidy()
    except OSError:
        pass


def unregister():
    bpy.types.IMAGE_HT_header.remove(in_header)
    bpy.types.TOPBAR_MT_render.remove(in_menu)
    for k, f in HOOKS:
        if f in getattr(bpy.app.handlers, k):
            getattr(bpy.app.handlers, k).remove(f)
    for c in reversed(CLASSES):
        bpy.utils.unregister_class(c)
