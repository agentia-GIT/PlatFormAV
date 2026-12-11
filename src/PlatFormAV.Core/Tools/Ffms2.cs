using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PlatFormAV.Core.Tools;

/// <summary>
/// Accès à FFMS2 (ffms2.dll, portable dans « codec ») : index de la vidéo conservé sur disque, décodeur gardé ouvert
/// et image demandée par instant sans relancer FFmpeg. Toute erreur est remontée par exception : l'appelant se replie sur FFmpeg.
/// </summary>
public static class Ffms2
{
    private const string Lib = "ffms2";
    private static string? _path;
    private static bool _resolverSet;
    private static bool _inited;
    private static readonly object Gate = new();

    [StructLayout(LayoutKind.Sequential)]
    internal struct ErrorInfo { public int ErrorType; public int SubType; public int BufferSize; public IntPtr Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TrackTimeBase { public long Num; public long Den; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FrameInfo { public long PTS; public int RepeatPict; public int KeyFrame; public long OriginalPTS; }

    // Début de FFMS_Frame : seuls Data[0] et Linesize[0] sont lus (disposition stable depuis FFMS2 2.x).
    [StructLayout(LayoutKind.Sequential)]
    internal struct Frame
    {
        public IntPtr Data0, Data1, Data2, Data3;
        public int Linesize0, Linesize1, Linesize2, Linesize3;
        public int EncodedWidth, EncodedHeight, EncodedPixelFormat, ScaledWidth, ScaledHeight, ConvertedPixelFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VideoProps
    {
        public int FPSDenominator, FPSNumerator, RFFDenominator, RFFNumerator, NumFrames;
    }

    [DllImport(Lib)] internal static extern void FFMS_Init(int a, int b);
    [DllImport(Lib)] internal static extern int FFMS_GetVersion();
    [DllImport(Lib)] internal static extern IntPtr FFMS_CreateIndexer([MarshalAs(UnmanagedType.LPUTF8Str)] string file, ref ErrorInfo e);
    [DllImport(Lib)] internal static extern IntPtr FFMS_DoIndexing2(IntPtr indexer, int handling, ref ErrorInfo e);
    [DllImport(Lib)] internal static extern IntPtr FFMS_ReadIndex([MarshalAs(UnmanagedType.LPUTF8Str)] string file, ref ErrorInfo e);
    [DllImport(Lib)] internal static extern int FFMS_WriteIndex([MarshalAs(UnmanagedType.LPUTF8Str)] string file, IntPtr index, ref ErrorInfo e);
    [DllImport(Lib)] internal static extern int FFMS_IndexBelongsToFile(IntPtr index, [MarshalAs(UnmanagedType.LPUTF8Str)] string file, ref ErrorInfo e);
    [DllImport(Lib)] internal static extern void FFMS_DestroyIndex(IntPtr index);
    [DllImport(Lib)] internal static extern int FFMS_GetFirstTrackOfType(IntPtr index, int type, ref ErrorInfo e);
    [DllImport(Lib)] internal static extern IntPtr FFMS_CreateVideoSource([MarshalAs(UnmanagedType.LPUTF8Str)] string file, int track, IntPtr index, int threads, int seekMode, ref ErrorInfo e);
    [DllImport(Lib)] internal static extern void FFMS_DestroyVideoSource(IntPtr v);
    [DllImport(Lib)] internal static extern IntPtr FFMS_GetVideoProperties(IntPtr v);
    [DllImport(Lib)] internal static extern IntPtr FFMS_GetFrame(IntPtr v, int n, ref ErrorInfo e);
    [DllImport(Lib)] internal static extern int FFMS_SetOutputFormatV2(IntPtr v, int[] formats, int w, int h, int resizer, ref ErrorInfo e);
    [DllImport(Lib)] internal static extern int FFMS_GetPixFmt([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Lib)] internal static extern IntPtr FFMS_GetTrackFromVideo(IntPtr v);
    [DllImport(Lib)] internal static extern int FFMS_GetNumFrames(IntPtr track);
    [DllImport(Lib)] internal static extern IntPtr FFMS_GetFrameInfo(IntPtr track, int frame);
    [DllImport(Lib)] internal static extern IntPtr FFMS_GetTimeBase(IntPtr track);

    /// <summary>Indique la bibliothèque à utiliser (chemin complet de ffms2.dll / libffms2.so). À appeler avant le premier usage.</summary>
    public static void Configure(string? libraryPath)
    {
        lock (Gate)
        {
            _path = libraryPath;
            if (!_resolverSet)
            {
                _resolverSet = true;
                NativeLibrary.SetDllImportResolver(typeof(Ffms2).Assembly, (name, asm, search) =>
                    name == Lib && _path != null && File.Exists(_path) ? NativeLibrary.Load(_path) : IntPtr.Zero);
            }
        }
    }

    public static bool Available(out string? version)
    {
        version = null;
        try
        {
            var v = FFMS_GetVersion();
            version = $"{(v >> 24) & 0xFF}.{(v >> 16) & 0xFF}.{(v >> 8) & 0xFF}";
            return true;
        }
        catch { return false; }
    }

    internal static string Message(ErrorInfo e) => e.Buffer == IntPtr.Zero ? $"code {e.ErrorType}/{e.SubType}" : Marshal.PtrToStringUTF8(e.Buffer) ?? "";

    internal static ErrorInfo NewError(IntPtr buf, int size) => new() { BufferSize = size, Buffer = buf };

    internal static void EnsureInit()
    {
        lock (Gate) { if (!_inited) { FFMS_Init(0, 0); _inited = true; } }
    }
}

/// <summary>Une vidéo ouverte dans FFMS2 : décodeur persistant, temps → image BMP (BGRA) redimensionnée.</summary>
public sealed class Ffms2Source : IDisposable
{
    private readonly object _lock = new();
    private IntPtr _index, _video, _err;
    private readonly double[] _times;
    private readonly double _first;
    private int _outH, _outW;
    private readonly int _bgra;
    private bool _disposed;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int FrameCount => _times.Length;
    public string Path { get; }

    private static string IndexFileFor(string cacheDir, string path)
    {
        var fi = new FileInfo(path);
        var key = $"{path.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        return System.IO.Path.Combine(cacheDir, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..24].ToLowerInvariant() + ".ffindex");
    }

    public Ffms2Source(string path, string cacheDir, int outHeight, int threads)
    {
        Path = path;
        Ffms2.EnsureInit();
        _err = Marshal.AllocHGlobal(1024);
        try
        {
            Directory.CreateDirectory(cacheDir);
            var idxFile = IndexFileFor(cacheDir, path);
            var e = Ffms2.NewError(_err, 1024);
            if (File.Exists(idxFile))
            {
                _index = Ffms2.FFMS_ReadIndex(idxFile, ref e);
                if (_index != IntPtr.Zero && Ffms2.FFMS_IndexBelongsToFile(_index, path, ref e) != 0)
                {
                    Ffms2.FFMS_DestroyIndex(_index);
                    _index = IntPtr.Zero;
                }
            }
            if (_index == IntPtr.Zero)
            {
                var ix = Ffms2.FFMS_CreateIndexer(path, ref e);
                if (ix == IntPtr.Zero) throw new InvalidOperationException("FFMS2 : lecture impossible. " + Ffms2.Message(e));
                _index = Ffms2.FFMS_DoIndexing2(ix, 0, ref e); // l'indexeur est libéré par FFMS2
                if (_index == IntPtr.Zero) throw new InvalidOperationException("FFMS2 : indexation impossible. " + Ffms2.Message(e));
                try { Ffms2.FFMS_WriteIndex(idxFile, _index, ref e); } catch { }
            }
            var track = Ffms2.FFMS_GetFirstTrackOfType(_index, 0, ref e);
            if (track < 0) throw new InvalidOperationException("FFMS2 : aucune piste vidéo.");
            _video = Ffms2.FFMS_CreateVideoSource(path, track, _index, Math.Clamp(threads, 1, 16), 1, ref e);
            if (_video == IntPtr.Zero) throw new InvalidOperationException("FFMS2 : décodeur indisponible. " + Ffms2.Message(e));

            var tr = Ffms2.FFMS_GetTrackFromVideo(_video);
            var tb = Marshal.PtrToStructure<Ffms2.TrackTimeBase>(Ffms2.FFMS_GetTimeBase(tr));
            var n = Ffms2.FFMS_GetNumFrames(tr);
            if (n <= 0 || tb.Den == 0) throw new InvalidOperationException("FFMS2 : index vide.");
            _times = new double[n];
            for (var i = 0; i < n; i++)
            {
                var fi = Marshal.PtrToStructure<Ffms2.FrameInfo>(Ffms2.FFMS_GetFrameInfo(tr, i));
                _times[i] = fi.PTS * (double)tb.Num / tb.Den / 1000.0; // la base de temps FFMS2 est en millisecondes
            }
            _first = _times[0];
            _bgra = Ffms2.FFMS_GetPixFmt("bgra");
            // La taille d'origine vient de la première image décodée.
            var f0 = GetRaw(0);
            Width = f0.EncodedWidth; Height = f0.EncodedHeight;
            SetHeight(outHeight);
        }
        catch { Dispose(); throw; }
    }

    private Ffms2.Frame GetRaw(int n)
    {
        var e = Ffms2.NewError(_err, 1024);
        var p = Ffms2.FFMS_GetFrame(_video, n, ref e);
        if (p == IntPtr.Zero) throw new InvalidOperationException("FFMS2 : image illisible. " + Ffms2.Message(e));
        return Marshal.PtrToStructure<Ffms2.Frame>(p);
    }

    public void SetHeight(int h)
    {
        lock (_lock)
        {
            if (h <= 0 || h > Height) h = Height;
            var w = Math.Max(2, (int)Math.Round((double)Width * h / Height / 2) * 2);
            h = Math.Max(2, h / 2 * 2);
            if (w == _outW && h == _outH) return;
            var e = Ffms2.NewError(_err, 1024);
            if (Ffms2.FFMS_SetOutputFormatV2(_video, new[] { _bgra, -1 }, w, h, 2, ref e) != 0)
                throw new InvalidOperationException("FFMS2 : conversion indisponible. " + Ffms2.Message(e));
            _outW = w; _outH = h;
        }
    }

    /// <summary>Image affichée à l'instant donné (secondes depuis le début de la vidéo), au format BMP 32 bits.</summary>
    public byte[] GrabBmp(double time)
    {
        lock (_lock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(Ffms2Source));
            var t = _first + Math.Max(0, time);
            var i = Array.BinarySearch(_times, t);
            if (i < 0) i = Math.Max(0, ~i - 1);
            var f = GetRaw(Math.Min(i, _times.Length - 1));
            int w = f.ScaledWidth, h = f.ScaledHeight, stride = f.Linesize0;
            if (w <= 0 || h <= 0 || f.Data0 == IntPtr.Zero) throw new InvalidOperationException("FFMS2 : image vide.");
            var rowBytes = w * 4;
            var data = new byte[54 + rowBytes * h];
            data[0] = (byte)'B'; data[1] = (byte)'M';
            BitConverter.GetBytes(data.Length).CopyTo(data, 2);
            BitConverter.GetBytes(54).CopyTo(data, 10);
            BitConverter.GetBytes(40).CopyTo(data, 14);
            BitConverter.GetBytes(w).CopyTo(data, 18);
            BitConverter.GetBytes(-h).CopyTo(data, 22);          // négatif : lignes de haut en bas
            BitConverter.GetBytes((short)1).CopyTo(data, 26);
            BitConverter.GetBytes((short)32).CopyTo(data, 28);
            BitConverter.GetBytes(rowBytes * h).CopyTo(data, 34);
            for (var y = 0; y < h; y++) Marshal.Copy(f.Data0 + y * stride, data, 54 + y * rowBytes, rowBytes);
            // Canal alpha à 255 : certains décodeurs d'images le prennent en compte.
            for (var k = 54 + 3; k < data.Length; k += 4) data[k] = 255;
            return data;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_video != IntPtr.Zero) Ffms2.FFMS_DestroyVideoSource(_video);
            if (_index != IntPtr.Zero) Ffms2.FFMS_DestroyIndex(_index);
            if (_err != IntPtr.Zero) Marshal.FreeHGlobal(_err);
            _video = _index = _err = IntPtr.Zero;
        }
    }
}

/// <summary>
/// Réserve de sources FFMS2 ouvertes. L'indexation d'un long film peut prendre du temps : elle se fait en arrière-plan
/// et, tant qu'elle n'est pas terminée, <see cref="TryGet"/> renvoie null (l'appelant utilise alors FFmpeg).
/// </summary>
public sealed class Ffms2Pool
{
    private sealed class Entry { public Ffms2Source? Source; public Task? Loading; public bool Broken; public long LastUse; }
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _cacheDir;
    private readonly int _max;
    private long _tick;

    public Ffms2Pool(string cacheDir, int maxOpen = 3) { _cacheDir = cacheDir; _max = Math.Max(1, maxOpen); }

    public int Threads { get; set; } = Math.Max(1, Environment.ProcessorCount / 2);
    public event Action<string>? Ready;

    public Ffms2Source? TryGet(string path, int outHeight)
    {
        Entry e;
        lock (_entries)
        {
            if (!_entries.TryGetValue(path, out e!)) { e = new Entry(); _entries[path] = e; }
            if (e.Broken) return null;
            e.LastUse = ++_tick;
            if (e.Source != null) return e.Source;
            if (e.Loading != null) return null;
            var entry = e;
            e.Loading = Task.Run(() =>
            {
                try
                {
                    var src = new Ffms2Source(path, _cacheDir, outHeight, Threads);
                    lock (_entries) { entry.Source = src; EvictLocked(path); }
                    Ready?.Invoke(path);
                }
                catch { lock (_entries) entry.Broken = true; }
            });
            return null;
        }
    }

    public void MarkBroken(string path)
    {
        lock (_entries)
        {
            if (_entries.TryGetValue(path, out var e)) { e.Broken = true; e.Source?.Dispose(); e.Source = null; }
        }
    }

    private void EvictLocked(string keep)
    {
        while (_entries.Values.Count(x => x.Source != null) > _max)
        {
            var victim = _entries.Where(kv => kv.Value.Source != null && !kv.Key.Equals(keep, StringComparison.OrdinalIgnoreCase))
                                 .OrderBy(kv => kv.Value.LastUse).Select(kv => kv.Key).FirstOrDefault();
            if (victim == null) break;
            _entries[victim].Source!.Dispose();
            _entries.Remove(victim);
        }
    }

    public void Clear()
    {
        lock (_entries)
        {
            foreach (var e in _entries.Values) e.Source?.Dispose();
            _entries.Clear();
        }
    }
}
