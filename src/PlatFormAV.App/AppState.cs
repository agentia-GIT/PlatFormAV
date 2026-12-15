using System.Diagnostics;
using PlatFormAV.Core.Editing;
using PlatFormAV.Core.Export;
using PlatFormAV.Core.Hardware;
using PlatFormAV.Core.Media;
using PlatFormAV.Core.Models;
using PlatFormAV.Core.Perf;
using PlatFormAV.Core.Settings;
using PlatFormAV.Core.Tools;

namespace PlatFormAV.App;

/// <summary>État partagé de l'application (réglages, outils FFmpeg, matériel, projet courant).</summary>
public static class AppState
{
    public static bool FirstRun { get; } = !File.Exists(SettingsStore.FilePath);
    public static AppSettings Settings { get; set; } = SettingsStore.Load();
    public static FfTools? Tools { get; set; }
    public static HardwareProfile? Hardware { get; set; }
    private static Project _project = new();
    public static Project Project { get => _project; set { _project = value; ApplyPerf(); } }
    public static UndoStack Undo { get; } = new();
    public static ProxyQueue Proxies { get; } = new(() => Project, () => Tools, () => Hardware);
    /// <summary>Aperçu « plein format » : ignore les proxys et ne réduit pas l'image.</summary>
    public static bool FullFrame { get; set; }

    /// <summary>Applique les réglages de performance du projet courant (cache, aperçus simultanés, annulation).</summary>
    public static void ApplyPerf()
    {
        var p = Project.Perf;
        PreviewGrabber.Configure(p);
        Undo.MaxDepth = p.UndoDepth;
    }

    public static void ReloadTools()
    {
        Tools = FfTools.Locate(string.IsNullOrWhiteSpace(Settings.FfmpegDir) ? null : Settings.FfmpegDir);
        ReloadExtraTools();
    }

    /// <summary>Version de FFMS2 détectée dans « codec » (null si absent ou inutilisable).</summary>
    public static string? Ffms2Version { get; private set; }

    public static void ReloadExtraTools()
    {
        PreviewGrabber.ResetFfms();
        try { Ffms2Version = ExtraTools.EnableFfms2(CodecDir); } catch { Ffms2Version = null; }
    }

    public static string CodecDir =>
        string.IsNullOrWhiteSpace(Settings.FfmpegDir) ? FfTools.DefaultCodecDir : Settings.FfmpegDir;

    // ── Cache des images clés ──
    private static readonly Dictionary<string, KeyframeIndex> Keyframes = new();
    private static readonly HashSet<string> Loading = new();
    public static event Action? KeyframesChanged;

    private static string Key(MediaSource s, int stream) => s.Path + "|" + stream;

    public static KeyframeIndex? TryKeyframes(MediaSource s, int stream)
    {
        var k = Key(s, stream);
        lock (Keyframes)
        {
            if (Keyframes.TryGetValue(k, out var idx)) return idx;
            if (Tools == null || !Loading.Add(k)) return null;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var idx = KeyframeDisk.TryLoad(KeyframeDisk.DefaultDir, s, stream);
                if (idx == null)
                {
                    idx = await KeyframeIndex.LoadAsync(Tools!, s.Path, stream, s.StartTime);
                    KeyframeDisk.Save(KeyframeDisk.DefaultDir, s, stream, idx);
                }
                lock (Keyframes) Keyframes[k] = idx;
                System.Windows.Application.Current?.Dispatcher.Invoke(() => KeyframesChanged?.Invoke());
            }
            catch { /* source illisible : pas d'images clés */ }
            finally { lock (Keyframes) Loading.Remove(k); }
        });
        return null;
    }

    public static async Task<KeyframeIndex?> KeyframesAsync(MediaSource s, int stream)
    {
        var k = Key(s, stream);
        lock (Keyframes) if (Keyframes.TryGetValue(k, out var cached)) return cached;
        if (Tools == null) return null;
        var idx = KeyframeDisk.TryLoad(KeyframeDisk.DefaultDir, s, stream);
        if (idx == null)
        {
            idx = await KeyframeIndex.LoadAsync(Tools, s.Path, stream, s.StartTime);
            KeyframeDisk.Save(KeyframeDisk.DefaultDir, s, stream, idx);
        }
        lock (Keyframes) Keyframes[k] = idx;
        return idx;
    }

    // ── Phrases des sous-titres (aperçu) ──
    private static readonly Dictionary<string, List<Cue>> SubCues = new();

    /// <summary>Phrases d'un flux de sous-titres texte (extraites une fois en SRT). Vide pour les sous-titres image.</summary>
    public static async Task<List<Cue>> SubtitleCuesAsync(MediaSource s, int stream)
    {
        var key = s.Path + "|" + stream;
        lock (SubCues) if (SubCues.TryGetValue(key, out var c)) return c;
        var list = new List<Cue>();
        var st = s.Stream(stream);
        if (Tools != null && st != null && !st.IsBitmapSubtitle && File.Exists(s.Path))
        {
            var tmp = Path.Combine(Path.GetTempPath(), "pfav_sub_" + Guid.NewGuid().ToString("N")[..8] + ".srt");
            try
            {
                var r = await ProcessRunner.RunAsync(Tools.FfmpegPath, new[] { "-y", "-v", "error", "-i", s.Path, "-map", $"0:{stream}", "-c:s", "srt", tmp });
                if (r.ExitCode == 0 && File.Exists(tmp)) list = SubtitleExport.ParseSrt(await File.ReadAllTextAsync(tmp));
            }
            catch { }
            finally { try { File.Delete(tmp); } catch { } }
        }
        lock (SubCues) SubCues[key] = list;
        return list;
    }

    public static void Save() { try { SettingsStore.Save(Settings); } catch { } }
}

/// <summary>
/// Extraction des images d'aperçu : proxy 540p si disponible, cache d'images en mémoire,
/// nombre de processus simultanés limité et décodage matériel avec repli automatique.
/// </summary>
public static class PreviewGrabber
{
    public static readonly FrameCache Cache = new();
    private static SemaphoreSlim _gate = new(2);
    private static int _gateSize = 2;
    private static PerfSettings _perf = new();
    private static bool _hwBroken;

    public static void Configure(PerfSettings p)
    {
        _perf = p;
        Cache.BudgetBytes = (long)Math.Clamp(p.FrameCacheMb, 0, 8192) << 20;
        var n = Math.Clamp(p.MaxPreviewJobs, 1, 8);
        if (n != _gateSize) { _gate = new SemaphoreSlim(n); _gateSize = n; }
        _hwBroken = false;
    }

    private static Ffms2Pool? _ffms;

    /// <summary>Referme les sources FFMS2 (après installation ou mise à jour de la bibliothèque).</summary>
    public static void ResetFfms()
    {
        var p = _ffms;
        _ffms = null;
        try { p?.Clear(); } catch { }
    }

    private static Ffms2Pool Ffms => _ffms ??= new Ffms2Pool(Path.Combine(KeyframeDisk.DefaultDir, "ffms"));

    /// <summary>Image d'un original par FFMS2 (null : indisponible, indexation en cours ou échec → FFmpeg).</summary>
    private static byte[]? TryFfms(MediaSource src, double srcTime, int height)
    {
        if (_perf.PreviewDecoder != "auto" || AppState.Ffms2Version == null || !File.Exists(src.Path)) return null;
        var pool = Ffms;
        var s = pool.TryGet(src.Path, height);
        if (s == null) return null;
        try
        {
            s.SetHeight(height > 0 ? height : s.Height);
            return s.GrabBmp(Math.Max(0, srcTime));
        }
        catch { pool.MarkBroken(src.Path); return null; }
    }

    public static async Task<byte[]?> GrabAsync(FfTools ff, MediaSource src, double srcTime, bool full, CancellationToken ct)
    {
        var proxy = full ? null : ProxyBuilder.PathIfValid(_perf, src);
        var height = full ? 0 : (proxy != null ? (_perf[src.Id]?.Height ?? _perf.ProxyHeight) : Math.Max(120, _perf.PreviewHeight));
        var fps = src.FirstVideo?.Fps ?? 25;
        var key = FrameCache.Key(proxy ?? src.Path, srcTime, height, fps);
        var hit = Cache.TryGet(key);
        if (hit != null) return hit;

        var path = proxy ?? src.Path;
        var t = srcTime;
        if (proxy != null)
        {
            var e = _perf[src.Id];
            // Le temps source est relatif au start_time de l'original ; celui du proxy peut différer de quelques centièmes.
            t = srcTime + src.StartTime - (e?.Start ?? 0);
        }
        var gate = _gate;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (proxy == null)
            {
                var viaFfms = await Task.Run(() => TryFfms(src, srcTime, height), ct).ConfigureAwait(false);
                if (viaFfms != null) { Cache.Put(key, viaFfms); return viaFfms; }
            }
            var useHw = proxy == null && _perf.PreviewHwDecode == "auto" && !_hwBroken;
            var data = await RunAsync(ff, path, t, height, useHw, ct).ConfigureAwait(false);
            if (data == null && useHw && !ct.IsCancellationRequested)
            {
                data = await RunAsync(ff, path, t, height, false, ct).ConfigureAwait(false);
                if (data != null) _hwBroken = true; // le décodage matériel échoue sur cette machine : on n'insiste plus
            }
            if (data != null) Cache.Put(key, data);
            return data;
        }
        finally { gate.Release(); }
    }

    private static async Task<byte[]?> RunAsync(FfTools ff, string path, double time, int height, bool hw, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ff.FfmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        var args = new List<string> { "-v", "error" };
        if (hw) args.AddRange(new[] { "-hwaccel", "auto" });
        args.AddRange(new[] { "-ss", Fmt.Sec(Math.Max(0, time)), "-i", path, "-frames:v", "1" });
        args.AddRange(new[] { "-vf", (height > 0 ? $"scale=-2:{height}," : "") + "format=yuvj420p" });
        args.AddRange(new[] { "-f", "image2pipe", "-c:v", "mjpeg", "-q:v", height == 0 ? "2" : "3", "-" });
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi)!;
        using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });
        var err = p.StandardError.ReadToEndAsync();
        using var ms = new MemoryStream();
        await p.StandardOutput.BaseStream.CopyToAsync(ms, ct).ConfigureAwait(false);
        await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        await err.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return ms.Length > 0 && p.ExitCode == 0 ? ms.ToArray() : null;
    }
}
