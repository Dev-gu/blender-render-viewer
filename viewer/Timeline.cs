using System;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace RenderViewer;

/// <summary>A timeline as in Blender: numbers above, a line where pictures are finished, and the blue playhead.</summary>
class Timeline : FrameworkElement
{
    Shot[] shots = new Shot[0];
    int now;
    public event Action<int> Moved;

    public void Show(Shot[] s, int place)
    {
        if (ReferenceEquals(s, shots) && place == now) return;
        shots = s;
        now = place;
        InvalidateVisual();
    }

    Brush B(string k) => (Brush)FindResource(k);
    FormattedText T(string s, Brush b) => new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, b, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    const double Side = 26, Top = 20;
    double First => shots[0].Number;
    double Reach => Math.Max(1, shots[shots.Length - 1].Number - First);
    double X(double n) => Side + (n - First) / Reach * Math.Max(1, ActualWidth - 2 * Side);

    protected override void OnRender(DrawingContext g)
    {
        double w = ActualWidth, h = ActualHeight;
        g.DrawRectangle(B("Deep"), null, new Rect(0, 0, w, h));
        if (shots.Length == 0 || w < 60) return;
        Brush ink = B("Ink"), soft = B("Soft"), blue = B("Accent"), line = B("Editor");
        double step = 1;
        foreach (var k in new[] { 1, 2, 5, 10, 20, 50, 100, 200, 500, 1000, 2000, 5000, 10000, 50000 }) { step = k; if (k / Reach * (w - 2 * Side) >= 56) break; }
        for (double n = Math.Ceiling(First / step) * step; n <= First + Reach; n += step)
        {
            double x = Math.Round(X(n)) + .5;
            g.DrawLine(new Pen(line, 1), new Point(x, Top), new Point(x, h));
            var t = T(n.ToString("0"), soft);
            g.DrawText(t, new Point(x - t.Width / 2, 3));
        }
        for (int i = 0; i < shots.Length;)   // finished stretches
        {
            int j = i;
            while (j + 1 < shots.Length && shots[j + 1].Number - shots[j].Number <= Math.Max(1, Reach / 400)) j++;
            double a = X(shots[i].Number), b = X(shots[j].Number);
            g.DrawRectangle(blue, null, new Rect(a, h - 5, Math.Max(2, b - a), 3));
            i = j + 1;
        }
        double p = X(shots[Math.Min(now, shots.Length - 1)].Number);
        g.DrawRectangle(blue, null, new Rect(Math.Round(p) - 1, Top - 2, 2, h - Top + 2));
        var c = T(shots[Math.Min(now, shots.Length - 1)].Number.ToString(), Brushes.White);
        double cw = Math.Max(26, c.Width + 12);
        g.DrawRoundedRectangle(blue, null, new Rect(p - cw / 2, 2, cw, 17), 4, 4);
        g.DrawText(c, new Point(p - c.Width / 2, 3));
    }

    void To(MouseEventArgs e)
    {
        if (shots.Length == 0) return;
        double n = First + (e.GetPosition(this).X - Side) / Math.Max(1, ActualWidth - 2 * Side) * Reach;
        int best = 0;
        for (int lo = 0, hi = shots.Length - 1; lo <= hi;)   // the nearest finished picture
        {
            int m = (lo + hi) / 2;
            if (Math.Abs(shots[m].Number - n) < Math.Abs(shots[best].Number - n)) best = m;
            if (shots[m].Number < n) lo = m + 1; else hi = m - 1;
        }
        Moved?.Invoke(best);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { CaptureMouse(); To(e); }
    protected override void OnMouseMove(MouseEventArgs e) { if (IsMouseCaptured) To(e); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();
}
