using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace RenderViewer
{

/// <summary>Reads the picture out of an OpenEXR file, as Blender and most other programs save them: in lines, without compression or with RLE, ZIP or PXR24, one layer or many.
/// What comes out is made for a look at it, not for work: white balance and colors as they are in the file, brightness as on any screen (sRGB).</summary>
static class Exr
{
    sealed class Channel { public string Name; public int Type, Every; }

    /// <summary>Blue, green, red, nothing: four bytes for each pixel, from the upper left. At most so many pixels wide, if width is given: then only every second, third... pixel is read. Null if the file is of a kind that is not known here.</summary>
    public static byte[] Read(byte[] file, int width, out int w, out int h)
    {
        w = h = 0;
        try { return Parts(file, width, ref w, ref h); }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or KeyNotFoundException or OutOfMemoryException or InvalidDataException or IOException or OverflowException) { return null; }   // cut off or broken
    }

    static byte[] Parts(byte[] f, int width, ref int w, ref int h)
    {
        if (BitConverter.ToInt32(f, 0) != 20000630) return null;
        int flags = BitConverter.ToInt32(f, 4);
        if ((flags & 0xA00) != 0) return null;   // tiles, or depth
        bool many = (flags & 0x1000) != 0;
        int at = 8;
        var parts = new List<Dictionary<string, (int at, int size)>>();
        do
        {
            var q = new Dictionary<string, (int, int)>();
            while (f[at] != 0)
            {
                var name = Word(f, ref at);
                Word(f, ref at);
                int size = BitConverter.ToInt32(f, at);
                if (size < 0) return null;
                q[name] = (at + 4, size);
                at = checked(at + 4 + size);
            }
            at++;
            parts.Add(q);
        }
        while (many && f[at] != 0);
        if (many) at++;

        // the picture itself: Blender calls it Combined (or Composite), other programs give it no name
        int part = -1, best = 0;
        Channel[] all = null;
        int[] rgb = null;
        for (int i = 0; i < parts.Count; i++)
        {
            if (!parts[i].TryGetValue("channels", out var c)) continue;
            var list = Channels(f, c.at);
            var title = parts[i].TryGetValue("name", out var n) ? Encoding.UTF8.GetString(f, n.at, n.size) : "";
            var found = Pick(list, title, out int good);
            if (found != null && good > best) { best = good; part = i; all = list; rgb = found; }
        }
        if (part < 0) return null;
        var head = parts[part];
        if (many && head.TryGetValue("type", out var kind) && Encoding.ASCII.GetString(f, kind.at, kind.size) != "scanlineimage") return null;
        int pack = f[head["compression"].at], box = head["dataWindow"].at, show = head["displayWindow"].at;
        int rows = pack switch { 0 or 1 or 2 => 1, 3 or 5 => 16, _ => 0 };
        if (rows == 0) return null;
        int x0 = BitConverter.ToInt32(f, box), y0 = BitConverter.ToInt32(f, box + 4), x1 = BitConverter.ToInt32(f, box + 8), y1 = BitConverter.ToInt32(f, box + 12);
        int sx = BitConverter.ToInt32(f, show), sy = BitConverter.ToInt32(f, show + 4), full = checked(BitConverter.ToInt32(f, show + 8) - sx + 1), tall = checked(BitConverter.ToInt32(f, show + 12) - sy + 1);
        int dw = checked(x1 - x0 + 1), dh = checked(y1 - y0 + 1);
        if (dw < 1 || dh < 1 || full < 1 || tall < 1 || dw > 65536 || dh > 65536 || full > 65536 || tall > 65536) return null;
        int step = width > 0 ? Math.Max(1, full / width) : 1;
        w = (full + step - 1) / step;
        h = (tall + step - 1) / step;
        var o = new byte[checked(w * h * 4)];

        // the table of where every block begins; those of the parts follow each other
        long table = at;
        for (int i = 0; i < part; i++) table += 8L * BitConverter.ToInt32(f, parts[i]["chunkCount"].at);
        int line = 0;
        var from = new int[all.Length];   // where a channel begins in a line
        for (int i = 0; i < all.Length; i++)
        {
            if (all[i].Every != 1) return null;
            from[i] = line;
            line = checked(line + dw * (all[i].Type == 1 ? 2 : 4));
        }
        byte[] a = new byte[checked(line * rows)], b = new byte[a.Length];
        for (int block = 0; block * rows < dh; block++)
        {
            int top = y0 + block * rows, n = Math.Min(rows, y0 + dh - top);
            bool wanted = false;
            for (int y = top; y < top + n; y++) wanted |= y >= sy && y < sy + tall && (y - sy) % step == 0;
            if (!wanted) continue;
            long p = BitConverter.ToInt64(f, checked((int)(table + 8L * block)));
            if (p <= 0) return null;   // not written to the end yet
            int q = checked((int)p) + (many ? 4 : 0);
            int y_ = BitConverter.ToInt32(f, q), size = BitConverter.ToInt32(f, q + 4), want = n * line;
            if (y_ != top || size < 0 || size > f.Length - q - 8) return null;
            byte[] d = Open(f, q + 8, size, want, pack, all, dw, n, a, b);
            if (d == null) return null;
            for (int y = top; y < top + n; y++)
            {
                if (y < sy || y >= sy + tall || (y - sy) % step != 0) continue;
                int to = (y - sy) / step * w * 4;
                for (int x = 0; x < w; x++, to += 4)
                {
                    int s = sx + x * step - x0;
                    if (s < 0 || s >= dw) continue;
                    for (int c = 0; c < 3; c++)
                    {
                        int k = rgb[c], g = (y - top) * line + from[k];
                        o[to + 2 - c] = all[k].Type == 1 ? Half[BitConverter.ToUInt16(d, g + s * 2)] : Shown(all[k].Type == 2 ? BitConverter.ToSingle(d, g + s * 4) : BitConverter.ToUInt32(d, g + s * 4));
                    }
                }
            }
        }
        return o;
    }

    static string Word(byte[] f, ref int at)
    {
        int a = at;
        while (f[at] != 0) at++;
        return Encoding.UTF8.GetString(f, a, at++ - a);
    }

    static Channel[] Channels(byte[] f, int at)
    {
        var o = new List<Channel>();
        while (f[at] != 0)
        {
            var c = new Channel { Name = Word(f, ref at), Type = BitConverter.ToInt32(f, at), Every = BitConverter.ToInt32(f, at + 8) == 1 && BitConverter.ToInt32(f, at + 12) == 1 ? 1 : 2 };
            if (c.Type < 0 || c.Type > 2) throw new InvalidDataException();
            o.Add(c);
            at += 16;
        }
        return o.ToArray();
    }

    /// <summary>Which channels are red, green and blue. good: how sure it is that this is the finished picture and not one of its passes.</summary>
    static int[] Pick(Channel[] all, string title, out int good)
    {
        good = 0;
        int[] o = null;
        for (int i = 0; i < all.Length; i++)
        {
            var n = all[i].Name;
            int dot = n.LastIndexOf('.');
            var last = n.Substring(dot + 1);
            if (last != "R" && last != "Y" && last != "V") continue;
            var layer = n.Substring(0, dot + 1);
            int g = last == "R" ? Array.FindIndex(all, c => c.Name == layer + "G") : i, b = last == "R" ? Array.FindIndex(all, c => c.Name == layer + "B") : i;
            if (g < 0 || b < 0) continue;
            var whole = title + "." + layer;
            int sure = (last == "R" ? 1 : 0) + (whole.Contains("Composite") ? 8 : whole.Contains("Combined") ? 6 : layer == "" ? 4 : 1);
            if (sure > good) { good = sure; o = new[] { i, g, b }; }
        }
        return o;
    }

    /// <summary>One block without its compression.</summary>
    static byte[] Open(byte[] f, int at, int size, int want, int pack, Channel[] all, int dw, int rows, byte[] a, byte[] b)
    {
        if (pack == 0 || size == want) { if (size < want) return null; Buffer.BlockCopy(f, at, a, 0, want); return a; }
        if (pack == 1)
        {
            int o = 0, end = at + size;
            while (at < end && o < want)
            {
                int n = (sbyte)f[at++];
                if (n < 0) { if (o - n > want || at - n > end) return null; Buffer.BlockCopy(f, at, a, o, -n); o -= n; at -= n; }
                else { if (o + n + 1 > want) return null; var v = f[at++]; for (int i = 0; i <= n; i++) a[o++] = v; }
            }
            return o == want ? Together(a, b, want) : null;
        }
        int need = want;
        if (pack == 5) { need = 0; foreach (var c in all) need += dw * rows * (c.Type == 0 ? 4 : c.Type == 1 ? 2 : 3); }
        if (size < 6) return null;
        using (var z = new DeflateStream(new MemoryStream(f, at + 2, size - 2), CompressionMode.Decompress))   // without the two bytes zlib puts in front
        {
            int n = 0, k;
            while (n < need && (k = z.Read(a, n, need - n)) > 0) n += k;
            if (n < need) return null;
        }
        if (pack != 5) return Together(a, b, want);
        int s = 0, t = 0;   // PXR24: the bytes of a line lie apart, each number as its distance from the one before
        for (int y = 0; y < rows; y++)
            foreach (var c in all)
            {
                int m = c.Type == 0 ? 4 : c.Type == 1 ? 2 : 3;
                uint v = 0;
                for (int x = 0; x < dw; x++)
                {
                    uint d = 0;
                    for (int i = 0; i < m; i++) d = d << 8 | a[s + i * dw + x];
                    v += c.Type == 2 ? d << 8 : d;
                    b[t++] = (byte)v;
                    b[t++] = (byte)(v >> 8);
                    if (c.Type != 1) { b[t++] = (byte)(v >> 16); b[t++] = (byte)(v >> 24); }
                }
                s += m * dw;
            }
        return b;
    }

    /// <summary>Undoes what makes the numbers easier to compress: each byte is the distance from the one before, and the halves of every number lie apart.</summary>
    static byte[] Together(byte[] a, byte[] b, int n)
    {
        for (int i = 1; i < n; i++) a[i] = (byte)(a[i - 1] + a[i] - 128);
        int half = (n + 1) / 2;
        for (int i = 0; i < n; i++) b[i] = a[(i & 1) == 0 ? i / 2 : half + i / 2];
        return b;
    }

    static readonly byte[] Half = Halves();

    static byte[] Halves()
    {
        var o = new byte[65536];
        for (int i = 0; i < 65536; i++)
        {
            int e = i >> 10 & 31, m = i & 1023;
            double v = e == 0 ? m * Math.Pow(2, -24) : e == 31 ? (m == 0 ? 1e9 : 0) : (1 + m / 1024.0) * Math.Pow(2, e - 15);
            o[i] = Shown((float)((i & 0x8000) != 0 ? -v : v));
        }
        return o;
    }

    static byte Shown(float v) => !(v > 0) ? (byte)0 : v >= 1 ? (byte)255 : (byte)(255 * (v <= .0031308f ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - .055) + .5);
}
}
