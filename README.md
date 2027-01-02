![Render Viewer for Blender: the viewer beside Blender's render window](docs/cover.jpg)

# Render Viewer for Blender

Watch an animation while it renders: the picture Blender is working on, and everything finished so far as a video.

- **Attaches by itself.** Start an animation render and the viewer opens at the side of Blender's render window. It follows when you move, maximize or minimize that window, and goes when you close it.
- **Plays what is finished** at the speed of your scene, with a timeline, sound from the sequencer, and new pictures added as they are done.
- **Tells you when it is done**: pictures finished, seconds a picture, time left.
- **Looks like Blender**, in the colors of the theme you use.
- **Light on the render.** The viewer is a small program of its own, drawn by the processor at low priority. It does not use the graphics card for playing, and only ever reads your pictures.

![The parts of the viewer: progress, detach, preview, play, timeline and time left](docs/parts.png)

## Install

Windows 10 or 11, Blender 4.2 or newer (tested with 5.3).

1. Download `render_viewer-1.2.0.zip` from [Releases](https://github.com/Dev-gu/blender-render-viewer/releases/latest).
2. Drag the zip into Blender, or use *Edit > Preferences > Get Extensions > Install from Disk*.

Windows may warn about the program inside because it is not signed. Its source is in [`viewer`](viewer).

## Use

- **Automatically:** render an animation (Ctrl F12). To switch that off: *Properties > Output > Render Viewer > Attach to the Render Window*.
- **Whenever you want:** *Render > Render Viewer*, or the film button in the header of the render window.

  ![The entry in Blender's Render menu](docs/menu.png)

- **Detach** makes it a window of its own, with a live view of the render beside the preview. **Attach** puts it back.

  ![The viewer as a window of its own, with the live render on the left](docs/window.png)

| | |
|---|---|
| Space | Play or pause |
| Left, Right | One picture back or on |
| Drag in the timeline | Move through the finished pictures |
| 1x | Playback speed |
| Last 5 Seconds | Play the newest part |
| Drag the outer edge | Width of the attached viewer |

## Good to know

- Blender has no way for an add-on to put a foreign panel inside its render window. The viewer is a separate window that lies exactly beside it, or over its right side when there is no room, for example when it is maximized.
- The preview works with PNG, JPEG, TIFF, BMP and OpenEXR pictures, and with renders straight into a video file.
- A video file can't be read until it is finished, so the add-on also saves its frames as small pictures in its own folder. That takes a twentieth of the render time at most: when frames are very quick, the preview leaves some out. The video has them all, and your output settings stay as they are. The small pictures go when you render the next video.
- OpenEXR, one layer or many, works with the codecs ZIP (Blender's own choice), RLE, Pxr24 and None. EXR files hold plain light, so the preview shows them without the look of your scene, such as AgX.
- Attaching and the live view need *Preferences > Interface > Temporary Editors > Render In: New Window*, which is Blender's default.
- Small preview copies are kept in the add-on's own user folder and removed after 30 days without use. Nothing is sent anywhere.

## Without Blender's add-on

`RenderViewer.exe` from the release also runs alone. *Open Pictures...* shows any picture sequence. It finds renders of the [Liminal](https://github.com/Dev-gu/Liminal) add-on by itself.

## Build

With the .NET SDK and Python: `python pack.py`. The results are in `dist`.

## License

GPL-3.0-or-later
