using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace RenderViewer;

/// <summary>Finds Blender's render window and has Windows mirror it. Nothing is ever sent to Blender.</summary>
static class Native
{
    delegate bool Each(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(Each f, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int n);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string c, string t);

    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] public struct Size { public int W, H; }
    [StructLayout(LayoutKind.Sequential)]
    public struct Props { public int Flags; public Rect To, From; public byte Opacity; public int Visible, ClientOnly; }
    [DllImport("dwmapi.dll")] public static extern int DwmRegisterThumbnail(IntPtr into, IntPtr from, out IntPtr id);
    [DllImport("dwmapi.dll")] public static extern int DwmUnregisterThumbnail(IntPtr id);
    [DllImport("dwmapi.dll")] public static extern int DwmQueryThumbnailSourceSize(IntPtr id, out Size s);
    [DllImport("dwmapi.dll")] public static extern int DwmUpdateThumbnailProperties(IntPtr id, ref Props p);

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int what, ref int v, int size);

    /// <summary>A title bar in the colours of the window below it.</summary>
    public static void TitleBar(IntPtr h, System.Windows.Media.Color back, System.Windows.Media.Color ink)
    {
        int dark = back.R + back.G + back.B < 384 ? 1 : 0, b = back.R | back.G << 8 | back.B << 16, i = ink.R | ink.G << 8 | ink.B << 16;
        DwmSetWindowAttribute(h, 20, ref dark, 4);
        DwmSetWindowAttribute(h, 35, ref b, 4);
        DwmSetWindowAttribute(h, 36, ref i, 4);
    }

    // ---- lying on another window without being tied to it ----

    [StructLayout(LayoutKind.Sequential)] struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct Monitor { public int Size; public Rect All, Work; public int Flags; }
    delegate void Event(IntPtr hook, uint what, IntPtr h, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint from, uint to, IntPtr mod, Event f, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out Rect r);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref Point p);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, int flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr m, ref Monitor i);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint what);
    [DllImport("user32.dll")] static extern int GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int c, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int what, out Rect r, int size);

    public enum Side { Right, Left, Inside }

    /// <summary>Calls back whenever a window of that program moves, comes to the front, is minimized or goes away. Blender takes no part in this.</summary>
    public sealed class Follow : IDisposable
    {
        readonly List<IntPtr> hooks = new();
        readonly Event keep;   // held so that it is not cleaned up while Windows still calls it
        public Follow(IntPtr window, Action changed)
        {
            GetWindowThreadProcessId(window, out uint pid);
            keep = (_, what, h, obj, _, _, _) => { if (h == window && obj == 0) changed(); };
            foreach (var (a, b) in new[] { (0x0003u, 0x0003u), (0x0016u, 0x0017u), (0x8001u, 0x8004u), (0x800Bu, 0x800Bu) })
                hooks.Add(SetWinEventHook(a, b, IntPtr.Zero, keep, pid, 0, 0));
        }
        public void Dispose() { foreach (var h in hooks) UnhookWinEvent(h); hooks.Clear(); }
    }

    public static bool Alive(IntPtr h) => IsWindow(h) && IsWindowVisible(h);
    public static bool Minimized(IntPtr h) => IsIconic(h);

    /// <summary>Puts window me beside the other one, or inside it at the right when there is no room beside it.</summary>
    public static Side Dock(IntPtr me, IntPtr other, double width)
    {
        double d = GetDpiForWindow(other) / 96.0;
        int want = (int)(width * d), least = Math.Min(want, (int)(360 * d));
        if (DwmGetWindowAttribute(other, 9, out var o, 16) != 0) GetClientRect(other, out o);
        var m = new Monitor { Size = Marshal.SizeOf<Monitor>() };
        GetMonitorInfo(MonitorFromWindow(other, 2), ref m);
        var side = IsZoomed(other) ? Side.Inside : m.Work.R - o.R >= least ? Side.Right : o.L - m.Work.L >= least ? Side.Left : Side.Inside;
        int x, y = o.T, w, h = o.B - o.T;
        if (side == Side.Right) { x = o.R; w = Math.Min(want, m.Work.R - o.R); }
        else if (side == Side.Left) { w = Math.Min(want, o.L - m.Work.L); x = o.L - w; }
        else
        {
            var p = new Point();
            GetClientRect(other, out var c);
            ClientToScreen(other, ref p);
            int bar = (int)(27 * d);   // the editor's own header stays free
            w = Math.Min(want, c.R * 3 / 5);
            x = p.X + c.R - w; y = p.Y + bar; h = c.B - bar;
        }
        // Right above the other window, and below everything that is above that one.
        var above = GetWindow(other, 3);
        bool there = above == me;
        SetWindowPos(me, there ? IntPtr.Zero : above, x, y, w, h, 0x0010u | (there ? 0x0004u : 0));
        return side;
    }

    public static void ShowOther(string title)
    {
        var h = FindWindow(null, title);
        if (h == IntPtr.Zero) return;
        if (IsIconic(h)) ShowWindow(h, 9);
        SetForegroundWindow(h);
    }

    public struct Found { public bool Running, Minimized; public IntPtr Window; }

    public static Found Blender(int only, string title)
    {
        var pids = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName("blender")) { if (only == 0 || p.Id == only) pids.Add((uint)p.Id); p.Dispose(); }
        IntPtr open = IntPtr.Zero, small = IntPtr.Zero;
        if (pids.Count > 0)
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out uint pid);
                if (!pids.Contains(pid) || !IsWindowVisible(h)) return true;
                var s = new StringBuilder(400);
                GetClassName(h, s, 400);
                if (s.ToString() != "GHOST_WindowClass") return true;
                GetWindowText(h, s, 400);
                var t = s.ToString();
                if (t != "Image Editor" && t != "Blender Render" && t != title) return true;
                if (IsIconic(h)) small = h; else if (open == IntPtr.Zero) open = h;
                return true;
            }, IntPtr.Zero);
        return new Found { Running = pids.Count > 0, Window = open != IntPtr.Zero ? open : small, Minimized = open == IntPtr.Zero && small != IntPtr.Zero };
    }
}
