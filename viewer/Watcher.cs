using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Media.Imaging;

namespace System.Runtime.CompilerServices { class IsExternalInit { } }

namespace RenderViewer
{

/// <summary>One finished picture. Preview is null until its small copy is made.</summary>
record Shot(int Number, string File, DateTime Made, string Preview);

/// <summary>What the Blender add-on writes down about the render.</summary>
class Session
{
    public int pid { get; set; }
    public bool rendering { get; set; }
    public bool video { get; set; }
    public bool animation { get; set; }
    public bool attach { get; set; }
    public double run { get; set; }
    public string title { get; set; }
    public string window { get; set; }
    public string folder { get; set; }
    public string prefix { get; set; } = "";
    public string suffix { get; set; } = "";
    public int width { get; set; }
    public int height { get; set; }
    public int start { get; set; }
    public int end { get; set; }
    public int step { get; set; } = 1;
    public double fps { get; set; }
    public double since { get; set; }
    public string sound { get; set; }
    public double sound_start { get; set; }
    public bool preview { get; set; }   // the frames of a video, left as pictures for this viewer alone
    public bool failed { get; set; }
    public string output { get; set; }
    public int done { get; set; }
    public double pace { get; set; }
    public Dictionary<string, string> colors { get; set; }
}

/// <summary>What is known at one moment. Never changed after it was made, so every thread may read it.</summary>
record State(string Folder, string Name, Shot[] Shots, Shot[] Playable, int Total, bool TotalKnown, double Fps, string Sound, double SoundStart, double Pace, Shot Newest, Native.Size Size, Session Session, bool Unknown);

/// <summary>Watches a folder of pictures, only ever reading it. Small copies go into the viewer's own cache folder.</summary>
sealed class Watcher : IDisposable
{
    public event Action<State> Changed;
    public static readonly string[] Kinds = { ".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp", ".exr" };
    readonly string cacheRoot, sessionFile;
    readonly CancellationTokenSource stop = new();
    readonly Dictionary<string, (DateTime made, long size)> whole = new();
    readonly Dictionary<string, DateTime> small = new();
    readonly Dictionary<string, DateTime> broken = new();   // could not be read: not tried again until they are written again
    volatile string wanted;     // chosen by hand, null = find it
    volatile bool again;
    string folder, cache, name;
    DateTime looked, sessionMade, aboutAt, scanned, folderMade;
    TimeSpan pause;
    bool waiting;
    Session session;
    List<Shot> shots = new();
    (int total, bool known, double fps, string sound, double soundStart) about;
    Native.Size size;

    public Watcher(string cacheRoot, string folder, string sessionFile)
    {
        this.cacheRoot = cacheRoot;
        this.sessionFile = sessionFile;
        wanted = folder;
        new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "watch" }.Start();
    }

    public bool ByHand => wanted != null;
    public void Choose(string f) { wanted = f; again = true; }
    public void Dispose() => stop.Cancel();

    void Loop()
    {
        Tidy();
        while (!stop.IsCancellationRequested)
        {
            bool more = false;
            try { more = Step(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            stop.Token.WaitHandle.WaitOne(more ? 5 : 1000);
        }
    }

    bool Step()
    {
        if (sessionFile != null && File.Exists(sessionFile) && File.GetLastWriteTimeUtc(sessionFile) is var t && t != sessionMade)
        {
            try { session = new JavaScriptSerializer().Deserialize<Session>(ReadText(sessionFile)); sessionMade = t; scanned = aboutAt = default; }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or FormatException) { }   // half written: next time
        }
        if (wanted != null) Use(wanted);
        else if (session != null) Use(session.folder);
        else if (sessionFile == null && (again || DateTime.UtcNow - looked > TimeSpan.FromSeconds(30)))
        {
            looked = DateTime.UtcNow;
            if (again || folder == null || !Busy(folder)) Use(Find() ?? folder);
        }
        again = false;
        if (folder == null) { Changed?.Invoke(null); return false; }

        // The folder's own date tells when a picture was added. Pictures written over do not change it, so everything is looked at too, less often the longer that takes.
        var made = Directory.Exists(folder) ? Directory.GetLastWriteTimeUtc(folder) : default;
        if (made != folderMade || waiting || DateTime.UtcNow - scanned > pause) { folderMade = made; var began = DateTime.UtcNow; Scan(); scanned = DateTime.UtcNow; pause = TimeSpan.FromSeconds(Math.Max(2, (scanned - began).TotalSeconds * 50)); }

        // Small copies, a few at a time so that new pictures are still noticed.
        var until = DateTime.UtcNow.AddSeconds(1.5);
        bool any = false;
        for (int i = 0; i < shots.Count && !stop.IsCancellationRequested; i++)
        {
            if (shots[i].Preview != null || broken.TryGetValue(shots[i].File, out var bad) && bad == shots[i].Made) continue;
            if (DateTime.UtcNow > until) { Tell(); return true; }
            if (Mine() is { preview: true })
            {
                // The large one goes: a whole video of them would fill the disk.
                var jpg = Path.ChangeExtension(shots[i].File, ".jpg");
                any = true;
                if (!Shrink(shots[i], jpg, 1280)) { broken[shots[i].File] = shots[i].Made; continue; }
                File.Delete(shots[i].File);
                shots[i] = shots[i] with { File = jpg, Preview = jpg };
                continue;
            }
            var to = Path.Combine(cache, Path.GetFileName(shots[i].File) + ".jpg");
            if (!Shrink(shots[i], to)) { broken[shots[i].File] = shots[i].Made; any = true; continue; }
            small[Path.GetFileName(to)] = shots[i].Made;
            shots[i] = shots[i] with { Preview = to };
            any = true;
        }
        if (any) Tell();
        return false;
    }

    void Scan()
    {
        var found = new List<Shot>();
        waiting = false;
        var s = Mine();
        var form = s == null ? new Regex(@"^(?:.*\D)?(\d{1,7})\.(?:png|jpe?g|tiff?|bmp|exr)$", RegexOptions.IgnoreCase)
            : s.preview ? new Regex(@"^frame_(\d{1,7})\.(?:png|jpg)$") : new Regex("^" + Regex.Escape(s.prefix ?? "") + @"(\d{1,7})" + Regex.Escape(s.suffix ?? "") + "$", RegexOptions.IgnoreCase);
        var since = s is { since: > 0 } ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(s.since) : default;
        if (Directory.Exists(folder))
            foreach (var f in new DirectoryInfo(folder).EnumerateFiles())
            {
                var m = form.Match(f.Name);
                if (!m.Success || !Kinds.Contains(f.Extension.ToLowerInvariant()) || f.LastWriteTimeUtc < since) continue;
                int n = int.Parse(m.Groups[1].Value);
                if (s != null && (n < s.start || n > s.end || (n - s.start) % Math.Max(1, s.step) != 0)) continue;
                var sign = (f.LastWriteTimeUtc, f.Length);
                if (!whole.TryGetValue(f.Name, out var w) || w != sign)
                {
                    if (!Whole(f)) { waiting = true; continue; }   // still being written: next time
                    whole[f.Name] = sign;
                }
                if (s is { preview: true } && f.Extension == ".jpg") { found.Add(new(n, f.FullName, f.LastWriteTimeUtc, f.FullName)); continue; }
                bool have = small.TryGetValue(f.Name + ".jpg", out var d) && d == f.LastWriteTimeUtc;
                found.Add(new(n, f.FullName, f.LastWriteTimeUtc, have ? Path.Combine(cache, f.Name + ".jpg") : null));
            }
        if (s is { preview: true }) found = found.GroupBy(q => q.Number).Select(g => g.OrderBy(q => q.Preview == null).First()).ToList();
        found.Sort((a, b) => a.Number.CompareTo(b.Number));
        shots = found;
        if (DateTime.UtcNow - aboutAt > TimeSpan.FromSeconds(60))
        {
            aboutAt = DateTime.UtcNow;
            about = s != null ? ((s.end - s.start) / Math.Max(1, s.step) + 1, true, s.fps > 0 ? s.fps : 24, s.step == 1 && s.sound != null && File.Exists(s.sound) ? s.sound : null, s.sound_start) : About(folder);
        }
        if (s is { width: > 0 }) size = new() { W = s.width, H = s.height };
        else if (size.W == 0 && shots.Count > 0 && Load(shots[0].File) is { } i) size = new() { W = i.PixelWidth, H = i.PixelHeight };
        Tell();
    }

    /// <summary>The session, unless another folder was chosen by hand.</summary>
    Session Mine() => wanted == null ? session : null;

    void Tell()
    {
        var all = shots.ToArray();
        var times = all.Select(s => s.Made).OrderBy(t => t).Skip(Math.Max(0, all.Length - 31)).ToArray();
        var gaps = times.Zip(times.Skip(1), (a, b) => (b - a).TotalSeconds).OrderBy(x => x).ToArray();
        int last = all.Length > 0 ? all[all.Length - 1].Number : 0;
        bool known = about.known && (Mine() != null || about.total >= last);
        var mine = Mine();
        var ready = all.Where(s => s.Preview != null).ToArray();
        if (mine is { preview: true }) ready = Held(ready, Math.Max(1, mine.step));
        Changed?.Invoke(new(folder, name, all, ready, known ? about.total : last, known,
            about.fps, about.sound, about.soundStart, mine is { preview: true } ? mine.pace : gaps.Length > 0 ? gaps[gaps.Length / 2] : 0,
            all.Aggregate((Shot)null, (a, b) => a == null || b.Made > a.Made ? b : a), size, Mine(), all.Length > 0 && all.All(s => s.Preview == null && broken.TryGetValue(s.File, out var t) && t == s.Made)));
    }

    /// <summary>Of quick renders only some frames are there. Each stays until the next, so that the speed is right.</summary>
    static Shot[] Held(Shot[] all, int step)
    {
        var row = new List<Shot>();
        for (int i = 0; i < all.Length; i++)
            for (int n = all[i].Number; n == all[i].Number || i + 1 < all.Length && n < all[i + 1].Number; n += step) row.Add(all[i] with { Number = n });
        return row.ToArray();
    }

    void Use(string f)
    {
        if (Mine() is { } s) name = s.title;
        if (string.IsNullOrEmpty(f) || f == folder) return;
        folder = f;
        whole.Clear();
        small.Clear();
        broken.Clear();
        shots = new();
        size = default;
        scanned = aboutAt = default;
        cache = Path.Combine(cacheRoot, Hash(f));
        Directory.CreateDirectory(cache);
        Directory.SetLastWriteTimeUtc(cache, DateTime.UtcNow);
        foreach (var i in new DirectoryInfo(cache).EnumerateFiles("*.jpg")) small[i.Name] = i.LastWriteTimeUtc;
        if (Mine() != null) return;
        var up = Directory.GetParent(f);
        name = up?.Name == "video" && up.Parent != null ? (up.Parent.Parent?.Name ?? "") + " \u203A " + up.Parent.Name : new DirectoryInfo(f).Name;
    }

    public static string Hash(string s)
    {
        using var h = SHA256.Create();
        return BitConverter.ToString(h.ComputeHash(Encoding.UTF8.GetBytes(s.ToLowerInvariant()))).Replace("-", "").Substring(0, 16);
    }

    /// <summary>A render that is going on is not left for another one.</summary>
    static bool Busy(string f) => Directory.Exists(f) && DateTime.UtcNow - Directory.GetLastWriteTimeUtc(f) < TimeSpan.FromMinutes(3);

    /// <summary>Without the add-on: the Liminal add-on saves to "clip folder/video/pictures" beside the .blend file, and Blender's list of recent files says where those are.</summary>
    static string Find()
    {
        var places = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Blender Foundation", "Blender");
        if (Directory.Exists(root))
            foreach (var v in Directory.GetDirectories(root))
            {
                var list = Path.Combine(v, "config", "recent-files.txt");
                if (!File.Exists(list)) continue;
                try { foreach (var l in ReadText(list).Split('\n')) if (l.Trim().Length > 0 && Path.GetDirectoryName(l.Trim()) is { Length: > 3 } d && !d.StartsWith(@"\\")) places.Add(d); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
            }
        string best = null;
        DateTime when = default;
        foreach (var d in places)
            try
            {
                if (!Directory.Exists(d)) continue;
                foreach (var c in Directory.GetDirectories(d).Concat(new[] { d }))
                {
                    var p = Path.Combine(c, "video", "pictures");
                    if (Directory.Exists(p) && Directory.GetLastWriteTimeUtc(p) is var t && t > when) (best, when) = (p, t);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return best;
    }

    /// <summary>Without the add-on: length and speed as the Liminal add-on leaves them beside the pictures. The sound is exactly as long as the film.</summary>
    static (int, bool, double, string, double) About(string folder)
    {
        double fps = 0;
        int sum = 0;
        string sound = null;
        var clip = Directory.GetParent(folder)?.Parent;
        try
        {
            var row = clip?.Parent == null ? new DirectoryInfo[0] : clip.Name.EndsWith(" Backrooms") ? clip.Parent.GetDirectories("* Backrooms") : new[] { clip };
            foreach (var c in row)
            {
                var j = Path.Combine(c.FullName, "cutout", "clip.json");
                if (!File.Exists(j)) continue;
                var t = ReadText(j, 4096);
                var r = Regex.Match(t, "\"fps\": *([\\d.]+)");
                if (r.Success && (fps == 0 || c.FullName == clip.FullName)) fps = double.Parse(r.Groups[1].Value, CultureInfo.InvariantCulture);
                var n = Regex.Match(t, "\"frames\": *(\\d+)");
                if (n.Success) sum += int.Parse(n.Groups[1].Value);
            }
            sound = row.SelectMany(c => c.GetFiles("backrooms_*.wav")).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (fps <= 0) fps = 24;
        double secs = sound == null ? 0 : WavSeconds(sound);
        int total = secs > 0 ? (int)Math.Round(secs * fps) : sum;
        return (total, total > 0, fps, sound, 1);
    }

    static double WavSeconds(string p)
    {
        try
        {
            using var r = new BinaryReader(Open(p));
            r.BaseStream.Position = 12;
            int rate = 0;
            while (r.BaseStream.Position + 8 <= r.BaseStream.Length)
            {
                var id = Encoding.ASCII.GetString(r.ReadBytes(4));
                uint n = r.ReadUInt32();
                long next = r.BaseStream.Position + n + (n & 1);
                if (id == "fmt ") { r.BaseStream.Position += 8; rate = r.ReadInt32(); }
                if (id == "data") return rate > 0 ? (double)n / rate : 0;
                r.BaseStream.Position = next;
            }
        }
        catch (IOException) { }
        return 0;
    }

    /// <summary>Opened so that Blender can write, replace or delete the file at any moment.</summary>
    static FileStream Open(string p) => new(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);

    static string ReadText(string p, int most = int.MaxValue)
    {
        using var f = Open(p);
        var b = new byte[(int)Math.Min(most, f.Length)];
        int n = Fill(f, b);
        return Encoding.UTF8.GetString(b, 0, n);
    }

    static int Fill(Stream f, byte[] b)
    {
        int n = 0, k;
        while (n < b.Length && (k = f.Read(b, n, b.Length - n)) > 0) n += k;
        return n;
    }

    static readonly byte[] End = { 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 };

    /// <summary>PNG and JPEG files are complete when their closing mark is there. Others are when nobody wrote to them for three seconds.</summary>
    static bool Whole(FileInfo i)
    {
        try
        {
            using var f = Open(i.FullName);
            if (f.Length < 60) return false;
            f.Seek(-8, SeekOrigin.End);
            var b = new byte[8];
            if (Fill(f, b) < 8) return false;
            var kind = i.Extension.ToLowerInvariant();
            return kind == ".png" ? b.SequenceEqual(End) : kind is ".jpg" or ".jpeg" ? b[6] == 0xFF && b[7] == 0xD9
                : DateTime.UtcNow - File.GetLastWriteTimeUtc(i.FullName) > TimeSpan.FromSeconds(3);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Reads a picture from start to end in one go, then lets the file go again.</summary>
    public static BitmapSource Load(string p, int width = 0)
    {
        try
        {
            var m = new MemoryStream();
            using (var f = Open(p))
            {
                if (f.Length > 1 << 30) return null;
                if (p.EndsWith(".exr", StringComparison.OrdinalIgnoreCase))
                {
                    var all = new byte[(int)f.Length];
                    if (Fill(f, all) < all.Length || Exr.Read(all, width, out int w, out int h) is not { } px) return null;
                    var e = BitmapSource.Create(w, h, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, px, w * 4);
                    e.Freeze();
                    return e;
                }
                f.CopyTo(m);
            }
            m.Position = 0;
            var i = new BitmapImage();
            i.BeginInit();
            i.CacheOption = BitmapCacheOption.OnLoad;
            i.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (width > 0) i.DecodePixelWidth = width;
            i.StreamSource = m;
            i.EndInit();
            i.Freeze();
            return i;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or OverflowException or System.Runtime.InteropServices.COMException) { return null; }
    }

    bool Shrink(Shot s, string to, int most = 960)
    {
        var i = Load(s.File, size.W > 0 ? Math.Min(most, size.W) : most);
        if (i == null) return false;
        var e = new JpegBitmapEncoder { QualityLevel = 88 };
        e.Frames.Add(BitmapFrame.Create(i));
        var part = to + ".part";
        using (var f = File.Create(part)) e.Save(f);
        File.SetLastWriteTimeUtc(part, s.Made);
        File.Delete(to);
        File.Move(part, to);
        return true;
    }

    /// <summary>Small copies not used for 30 days go. Only folders the viewer made itself.</summary>
    void Tidy()
    {
        try
        {
            Directory.CreateDirectory(cacheRoot);
            foreach (var d in Directory.GetDirectories(cacheRoot))
                if (Regex.IsMatch(Path.GetFileName(d), "^[0-9A-F]{16}$") && DateTime.UtcNow - Directory.GetLastWriteTimeUtc(d) > TimeSpan.FromDays(30))
                    Directory.Delete(d, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
}
