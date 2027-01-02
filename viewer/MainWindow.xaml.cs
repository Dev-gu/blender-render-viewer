using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace RenderViewer;

public partial class MainWindow : Window
{
    readonly Watcher watcher;
    readonly bool blender;          // opened from Blender
    readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly MediaPlayer sound = new();
    readonly AutoResetEvent draw = new(false);
    readonly Stopwatch clock = new();
    readonly Geometry playShape = Geometry.Parse("M0,0 L9,6 L0,12 Z"), pauseShape = Geometry.Parse("M0,0 H3 V11 H0 Z M6,0 H9 V11 H6 Z");
    State state;
    Session painted;
    IntPtr me, mirror, mirrored;
    Shot liveShown;
    bool playing, wholeWindow;
    volatile bool closing;
    string soundFile;
    double place, from, speed = 1;  // from: place in the preview at which the clock was started
    volatile Shot want;             // picture the drawing thread shows next
    volatile bool sharp;            // paused: the original instead of the small copy

    public MainWindow(string title, string folder, string session, string cache)
    {
        InitializeComponent();
        Title = title;
        blender = session != null;
        watcher = new Watcher(cache ?? Cache(), folder, session);
        watcher.Changed += s => Dispatcher.BeginInvoke(new Action(() => Got(s)));
        SourceInitialized += (_, _) => { me = new WindowInteropHelper(this).Handle; Bar_(); };
        LayoutUpdated += (_, _) => Place();
        Line.Moved += i => { Set(i); Restart(); Update(); };
        tick.Tick += (_, _) => Look();
        tick.Start();
        PreviewKeyDown += OnKey;
        new Thread(Draw) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "draw" }.Start();
        Closed += (_, _) => { closing = true; follow?.Dispose(); draw.Set(); watcher.Dispose(); sound.Close(); Unmirror(); };
    }

    /// <summary>Beside the program when it may write there, otherwise with the user's own app data.</summary>
    static string Cache()
    {
        var near = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cache");
        try { Directory.CreateDirectory(near); File.WriteAllText(Path.Combine(near, ".try"), ""); File.Delete(Path.Combine(near, ".try")); return near; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RenderViewer", "cache"); }
    }

    // ---- colours of the Blender theme in use ----------------------------------------

    void Paint(Session s)
    {
        if (s?.colors == null || ReferenceEquals(s, painted)) return;
        painted = s;
        foreach (var c in s.colors)
            if (Application.Current.Resources.Contains(c.Key))
                try { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(c.Value)); b.Freeze(); Application.Current.Resources[c.Key] = b; }
                catch (FormatException) { }
        Bar_();
        Line.InvalidateVisual();
    }

    void Bar_() { if (me != IntPtr.Zero) Native.TitleBar(me, ((SolidColorBrush)FindResource("Gap")).Color, ((SolidColorBrush)FindResource("Ink")).Color); }

    // ---- what the watcher found -----------------------------------------------------

    void Got(State s)
    {
        if (closing) return;
        if (s?.Folder != state?.Folder) { Pause(); Screen.Source = null; want = null; liveShown = null; place = 0; }
        bool atStart = state == null || state.Playable.Length == 0;
        var at = Current();
        state = s;
        Paint(s?.Session);
        if (s?.Session is { attach: true, animation: true, rendering: true } n_ && n_.run != run) { run = n_.run; wantAttach = true; }
        int n = s?.Playable.Length ?? 0;
        Wait.Visibility = n == 0 ? Visibility.Visible : Visibility.Collapsed;
        var kind = Path.GetExtension(s?.Session?.suffix ?? "").ToLowerInvariant();
        Wait.Text = s?.Session is { video: true, preview: false } ? "This render goes straight into a video file.\nRestart Blender once to get a preview of it."
            : s?.Session is { failed: true } ? "Blender could not save previews of this video.\nThe video itself is not affected."
            : kind != "" && !Watcher.Kinds.Contains(kind) ? $"{kind.TrimStart('.').ToUpperInvariant()} pictures can't be shown here.\nThe live view and the preview of PNG, JPEG, TIFF and EXR renders work."
            : s is { Unknown: true } ? "These pictures can't be read here.\nFor EXR, the codecs ZIP, RLE, Pxr24 and None work."
            : s != null && s.Shots.Length > 0 ? "Preparing the preview" : "No finished pictures yet";
        Keys.IsEnabled = Newest.IsEnabled = n > 0;
        Sound.Visibility = s?.Sound != null ? Visibility.Visible : Visibility.Collapsed;
        if (s?.Sound != soundFile)
        {
            soundFile = s?.Sound;
            sound.Close();
            if (soundFile != null) sound.Open(new Uri(soundFile));
        }
        FirstField.Text = n > 0 ? "First  " + s.Playable[0].Number : "First";
        LastField.Text = n > 0 ? "Last  " + s.Playable[n - 1].Number : "Last";
        if (n == 0) { if (playing) Pause(); place = 0; want = null; Screen.Source = null; Set(0); }
        else if (!playing)
        {
            // Stay on the same picture when pictures are added before it.
            int i = at == null ? 0 : Array.FindIndex(s.Playable, q => q.Number >= at.Number);
            Set(i < 0 ? n - 1 : i);
            if (atStart || Current() != want) Update();
        }
        Look();
    }

    /// <summary>Once a second: the numbers and the picture on the left.</summary>
    void Look()
    {
        var s = state;
        var b = Native.Blender(s?.Session?.pid ?? 0, s?.Session?.window);
        Dock(b);
        Auto.Visibility = watcher.ByHand ? Visibility.Visible : Visibility.Collapsed;
        Where.Text = s?.Name ?? "";
        Where.ToolTip = s?.Session is { preview: true } v ? v.output : s?.Folder;
        bool told = s?.Session != null, on = told && s.Session.rendering && b.Running;
        int made = told && s.Session.preview ? s.Session.done : 0;
        if (s?.Newest == null)
        {
            Count.Text = on ? $"{made} / {s.Total}" : "";
            Bar.Width = 0;
            Status.Text = on ? made > 0 ? "Rendering" : "Rendering the first picture" : b.Running ? "Waiting for a render" : "Blender is not open";
            Live(b, on, 0, s);
            return;
        }
        int done = told && s.Session.preview ? made : s.Shots.Length, rest = Math.Max(0, s.Total - done);
        double quiet = Math.Max(0, (DateTime.UtcNow - s.Newest.Made).TotalSeconds);
        bool complete = s.TotalKnown && rest == 0, active = told ? on : !complete && b.Running && quiet < Math.Max(120, s.Pace * 6);
        Count.Text = s.TotalKnown ? $"{done} / {s.Total}   ({Math.Floor(100.0 * done / s.Total)}%)" : $"{done} pictures";
        Bar.Width = s.TotalKnown ? Track.ActualWidth * Math.Min(1, (double)done / s.Total) : 0;
        if (complete) Status.Text = told && s.Session.preview ? on ? "Finishing the video" : "The video is finished" : "All pictures are finished";
        else if (!active) Status.Text = b.Running ? $"Not rendering. The newest picture is {Span(quiet)} old" : $"Blender is not open. The newest picture is {Span(quiet)} old";
        else if (s.TotalKnown && s.Pace > 0)
        {
            var end = DateTime.Now.AddSeconds(rest * s.Pace);
            Status.Text = $"{Pace(s.Pace)} a picture     About {Span(rest * s.Pace)} left     Done around {end:t}{(end.Date == DateTime.Today ? "" : end.Date == DateTime.Today.AddDays(1) ? " tomorrow" : end.Date < DateTime.Today.AddDays(7) ? " on " + end.ToString("dddd") : " on " + end.ToString("d"))}";
        }
        else Status.Text = s.Pace > 0 ? $"{Pace(s.Pace)} a picture" : "Rendering";
        Live(b, active, quiet, s);
    }

    void Live(Native.Found b, bool active, double quiet, State s)
    {
        bool can = docked == IntPtr.Zero && active && b.Window != IntPtr.Zero && !b.Minimized && Mirror(b.Window);
        if (!can) Unmirror();
        Whole.Visibility = can ? Visibility.Visible : Visibility.Hidden;
        LivePicture.Visibility = can ? Visibility.Collapsed : Visibility.Visible;
        var last = s?.Newest;
        if (can)
        {
            LiveTitle.Text = "Rendering, Live";
            LiveNote.Text = last == null ? "" : $"Picture {last.Number} finished {Span(quiet)} ago";
            liveShown = null;
            LivePicture.Source = null;
            Place();
            return;
        }
        LiveTitle.Text = "Newest Picture";
        LiveNote.Text = !active ? "" : b.Minimized ? "For the live view, open Blender's render window (it is minimized)" : "For the live view, open Blender's render window";
        LiveNote.ToolTip = active ? LiveNote.Text : null;
        if (last == null) { LivePicture.Source = null; liveShown = null; }
        else if (last.File != liveShown?.File || last.Made != liveShown.Made)
        {
            liveShown = last;
            Task.Run(() => { var i = Watcher.Load(last.File, 1280); Dispatcher.BeginInvoke(new Action(() => { if (liveShown == last && i != null) LivePicture.Source = i; })); });
        }
    }

    static string Pace(double s) => s < 1 ? "Under a second" : s < 10 ? $"{s:0.#} seconds" : Span(s);
    static string Span(double s) => s < 1.5 ? "1 second" : s < 90 ? $"{s:0} seconds" : s < 5400 ? $"{s / 60:0} minutes" : $"{Math.Floor(s / 3600)} h {Math.Floor(s % 3600 / 60)} min";

    // ---- Blender's window, mirrored by Windows ----------------------------------------

    bool Mirror(IntPtr w)
    {
        if (mirror != IntPtr.Zero && mirrored == w) return true;
        Unmirror();
        if (me == IntPtr.Zero || Native.DwmRegisterThumbnail(me, w, out mirror) != 0) { mirror = IntPtr.Zero; return false; }
        mirrored = w;
        return true;
    }

    void Unmirror()
    {
        if (mirror != IntPtr.Zero) Native.DwmUnregisterThumbnail(mirror);
        mirror = mirrored = IntPtr.Zero;
    }

    void Place()
    {
        if (mirror == IntPtr.Zero || LiveBox.ActualWidth < 2 || Native.DwmQueryThumbnailSourceSize(mirror, out var z) != 0 || z.W < 1 || z.H < 1) return;
        double d = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var o = LiveBox.TranslatePoint(new Point(), this);
        double w = LiveBox.ActualWidth * d, h = LiveBox.ActualHeight * d;
        var cut = new Native.Rect { R = z.W, B = z.H };
        if (!wholeWindow && state?.Size is { W: > 0 } i)
        {
            // Blender shows the picture in the middle, below a bar, at 1/1, 1/2, 1/3 ... of its size.
            int bar = (int)(27 * d);
            int n = Math.Max(1, (int)Math.Ceiling(Math.Max((double)i.W / z.W, (double)i.H / Math.Max(1, z.H - bar))));
            int pw = i.W / n, ph = i.H / n, pl = (z.W - pw) / 2, pt = bar + (z.H - bar - ph) / 2;
            if (pw > 50 && ph > 50) cut = new() { L = Math.Max(0, pl), T = Math.Max(0, pt), R = Math.Min(z.W, pl + pw), B = Math.Min(z.H, pt + ph) };
        }
        z = new() { W = cut.R - cut.L, H = cut.B - cut.T };
        double k = Math.Min(w / z.W, h / z.H);
        int l = (int)(o.X * d + (w - z.W * k) / 2), t = (int)(o.Y * d + (h - z.H * k) / 2);
        var p = new Native.Props { Flags = 1 | 2 | 4 | 8 | 16, From = cut, To = new() { L = l, T = t, R = l + (int)(z.W * k), B = t + (int)(z.H * k) }, Opacity = 255, Visible = 1, ClientOnly = 1 };
        Native.DwmUpdateThumbnailProperties(mirror, ref p);
    }

    // ---- attached to Blender's render window ---------------------------------------------

    bool wantAttach;
    IntPtr docked;
    Native.Follow follow;
    double run, dockWidth = 480;
    Rect free;                  // where the window was before
    Native.Side side;
    DateTime gone;

    void Dock(Native.Found b)
    {
        bool here = b.Window != IntPtr.Zero;
        Attach.Visibility = here || docked != IntPtr.Zero ? Visibility.Visible : Visibility.Collapsed;
        if (docked != IntPtr.Zero && !Native.Alive(docked))
        {
            // The render window was closed. It may come back at once, so wait a moment before going away with it.
            Hide();
            if (here && b.Window != docked) { Follow(b.Window); return; }
            if (gone == default) gone = DateTime.UtcNow;
            if (DateTime.UtcNow - gone > TimeSpan.FromSeconds(6)) { wantAttach = false; if (blender) Close(); else Loose(); }
            return;
        }
        if (wantAttach && docked == IntPtr.Zero && here && !b.Minimized)
        {
            free = new Rect(Left, Top, Width, Height);
            if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            MinWidth = MinHeight = 0;
            ShowInTaskbar = false;
            Topmost = false;
            Shape(true);
            Follow(b.Window);
        }
        else if (docked != IntPtr.Zero) Stick();
    }

    void Follow(IntPtr w)
    {
        docked = w;
        gone = default;
        follow?.Dispose();
        follow = new Native.Follow(w, Stick);
        Stick();
    }

    void Stick()
    {
        if (docked == IntPtr.Zero || closing || !Native.Alive(docked)) return;
        if (Native.Minimized(docked)) { Hide(); return; }
        if (!IsVisible) { ShowActivated = false; Show(); }
        side = Native.Dock(me, docked, dockWidth);
        Edge.HorizontalAlignment = side == Native.Side.Right ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    }

    void Loose()
    {
        follow?.Dispose();
        follow = null;
        docked = IntPtr.Zero;
        gone = default;
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResize;
        ShowInTaskbar = true;
        Topmost = Pin.IsChecked == true;
        Shape(false);
        (Left, Top, Width, Height, MinWidth, MinHeight) = (free.X, free.Y, free.Width, free.Height, 860, 420);
        if (!IsVisible) Show();
        Bar_();
    }

    /// <summary>Attached, the render window itself is the live view, so only the preview, the timeline and the progress are shown.</summary>
    void Shape(bool slim)
    {
        var wide = slim ? Visibility.Collapsed : Visibility.Visible;
        Attach.IsChecked = slim;
        Attach.Content = slim ? "Detach" : "Attach";
        foreach (var e in new UIElement[] { Where, Pick, Pin, LiveArea, Newest, FirstBox, LastBox, Hints }) e.Visibility = wide;
        Edge.Visibility = slim ? Visibility.Visible : Visibility.Collapsed;
        LiveColumn.MinWidth = slim ? 0 : 260;
        LiveColumn.Width = slim ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        LiveGap.Width = new GridLength(slim ? 0 : 3);
        HeadLeft.Width = slim ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        HeadMid.Width = slim ? new GridLength(1, GridUnitType.Star) : new GridLength(340);
        HeadRight.Width = slim ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        Track.Margin = new Thickness(0, 0, slim ? 6 : 0, 0);
    }

    void AttachClick(object _, RoutedEventArgs __)
    {
        if (wantAttach == (Attach.IsChecked == true)) return;
        wantAttach = !wantAttach;
        if (!wantAttach) Loose();
        Look();
    }

    void EdgeMoved(object _, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        dockWidth = Math.Max(360, ActualWidth + (side == Native.Side.Right ? e.HorizontalChange : -e.HorizontalChange));
        Stick();
    }

    // ---- the preview --------------------------------------------------------------------

    Shot Current() => state is { Playable.Length: > 0 } s ? s.Playable[Clamp(place)] : null;
    int Clamp(double p) => (int)Math.Max(0, Math.Min(p, state.Playable.Length - 1));

    void Set(double p)
    {
        place = p;
        var c = Current();
        NowField.Text = c?.Number.ToString() ?? "";
        Spot.Text = c == null ? "" : $"{Time(place)} / {Time(state.Playable.Length)}";
        Line.Show(state?.Playable ?? new Shot[0], c == null ? 0 : Clamp(place));
    }

    string Time(double pictures) { var t = TimeSpan.FromSeconds(pictures / state.Fps); return $"{(int)t.TotalMinutes}:{t.Seconds:00}"; }

    void Update()
    {
        var c = Current();
        if (c == null || (c == want && sharp == !playing)) return;
        want = c;
        sharp = !playing;
        draw.Set();
    }

    void Advance(object _, EventArgs __)
    {
        if (!playing || state == null) return;
        double p = from + clock.Elapsed.TotalSeconds * speed * state.Fps;
        if (p >= state.Playable.Length) { Set(0); Restart(); p = 0; }   // from the start again, with what was finished meanwhile
        if ((int)p == (int)place && want != null) return;
        Set(p);
        Update();
    }

    void Restart()
    {
        from = place;
        clock.Restart();
        // Sound only where it fits: at normal speed, and once the strip has begun.
        if (playing && Sound.IsChecked == true && speed == 1 && soundFile != null && Current() is { } c && c.Number >= state.SoundStart)
        {
            sound.Position = TimeSpan.FromSeconds((c.Number - state.SoundStart) / state.Fps);
            sound.Play();
        }
        else sound.Pause();
    }

    void Pause()
    {
        if (playing) CompositionTarget.Rendering -= Advance;   // costs nothing while it stands still
        playing = false;
        clock.Stop();
        sound.Pause();
        PlayIcon.Data = playShape;
        if (state != null) Update();
    }

    void PlayClick(object _, RoutedEventArgs __)
    {
        if (playing) { Pause(); return; }
        if (state is not { Playable.Length: > 0 }) return;
        if (place >= state.Playable.Length - 1) Set(0);
        playing = true;
        CompositionTarget.Rendering += Advance;
        PlayIcon.Data = pauseShape;
        Restart();
        Update();
    }

    void Go(double p) { Pause(); if (state is { Playable.Length: > 0 }) { Set(Clamp(p)); Update(); } }
    void FirstClick(object _, RoutedEventArgs __) => Go(0);
    void LastClick(object _, RoutedEventArgs __) => Go(double.MaxValue);
    void BackClick(object _, RoutedEventArgs __) => Go(Math.Floor(place) - 1);
    void OnClick(object _, RoutedEventArgs __) => Go(Math.Floor(place) + 1);

    void NewestClick(object _, RoutedEventArgs __)
    {
        Set(Math.Max(0, state.Playable.Length - 5 * state.Fps));
        if (playing) Restart(); else PlayClick(null, null);
    }

    void SpeedClick(object _, RoutedEventArgs __)
    {
        speed = speed switch { 1 => 2, 2 => .25, .25 => .5, _ => 1 };
        Speed.Content = $"{speed}x";
        Restart();
    }

    void SoundClick(object _, RoutedEventArgs __) { if (playing) Restart(); }
    void PinClick(object _, RoutedEventArgs __) => Topmost = Pin.IsChecked == true;
    void WholeClick(object _, RoutedEventArgs __) { wholeWindow = Whole.IsChecked == true; Place(); }

    void OnKey(object _, KeyEventArgs e)
    {
        if (e.Key == Key.Space) PlayClick(null, null);
        else if (e.Key == Key.Left) BackClick(null, null);
        else if (e.Key == Key.Right) OnClick(null, null);
        else return;
        e.Handled = true;
    }

    /// <summary>Loads pictures away from the window's own thread. When it cannot keep up, pictures are left out and the speed stays right.</summary>
    void Draw()
    {
        while (true)
        {
            draw.WaitOne();
            if (closing) return;
            var w = want;
            bool s = sharp;
            if (w == null) continue;
            if (s) { Thread.Sleep(60); if (want != w || sharp != s) draw.Set(); }
            var i = s && want == w ? Watcher.Load(w.File) ?? Watcher.Load(w.Preview) : Watcher.Load(w.Preview);
            if (i == null) continue;
            try { Dispatcher.Invoke(() => { if (want != null) Screen.Source = i; }, DispatcherPriority.Render); }
            catch (TaskCanceledException) { return; }
        }
    }

    void PickClick(object _, RoutedEventArgs __)
    {
        var d = new Microsoft.Win32.OpenFileDialog { Title = "Choose any picture of the sequence", Filter = "Pictures|*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.bmp;*.exr" };
        if (state != null && Directory.Exists(state.Folder)) d.InitialDirectory = state.Folder;
        if (d.ShowDialog(this) == true) watcher.Choose(Path.GetDirectoryName(d.FileName));
    }

    void AutoClick(object _, RoutedEventArgs __) => watcher.Choose(null);
}
