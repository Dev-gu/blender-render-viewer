using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace RenderViewer;

/// <summary>
/// RenderViewer.exe                          finds a render by itself
/// RenderViewer.exe --folder "path"          pictures of one folder
/// RenderViewer.exe --session "file.json"    opened by the Blender add-on, which keeps that file current
/// --cache "path"                            where the small preview copies go
/// </summary>
public partial class App : Application
{
    Mutex one;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Drawn by the processor, so the graphics card stays free for the render.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        string folder = null, session = null, cache = null;
        for (int i = 0; i + 1 < e.Args.Length; i++)
        {
            if (e.Args[i] == "--folder") folder = e.Args[i + 1];
            if (e.Args[i] == "--session") session = e.Args[i + 1];
            if (e.Args[i] == "--cache") cache = e.Args[i + 1];
        }
        var title = session != null ? "Blender Render Viewer" : folder != null ? "Render Viewer - Folder" : "Render Viewer";
        one = new Mutex(true, "RenderViewer." + title + (session == null ? "" : "." + Watcher.Hash(session)), out bool first);
        if (!first) { Native.ShowOther(title); Shutdown(); return; }
        new MainWindow(title, folder, session, cache).Show();
    }
}
