using System.Diagnostics;
using System.Globalization;
using PlatFormAV.Core.Hardware;
using PlatFormAV.Core.Media;
using PlatFormAV.Core.Models;

namespace PlatFormAV.Core.Perf;

public sealed class ProjectMetrics
{
    public int Clips { get; set; }
    public int VideoTracks { get; set; }
    public int Sources { get; set; }
    public double SourceHours { get; set; }
    public int MaxHeight { get; set; }
    public double TotalGb { get; set; }
    public int ProxiesReady { get; set; }
    public int VideoSources { get; set; }

    public static ProjectMetrics Measure(Project p)
    {
        var m = new ProjectMetrics
        {
            Clips = p.AllClips.Count(),
            VideoTracks = p.Tracks.Count(t => t.Kind == TrackKind.Video),
            Sources = p.Sources.Count,
            VideoSources = p.Sources.Count(s => s.FirstVideo != null),
            SourceHours = p.Sources.Sum(s => s.Duration) / 3600.0,
            MaxHeight = p.Sources.Select(s => s.FirstVideo?.Height ?? 0).DefaultIfEmpty(0).Max(),
            TotalGb = p.Sources.Sum(s => { try { return File.Exists(s.Path) ? new FileInfo(s.Path).Length : 0; } catch { return 0L; } }) / 1073741824.0,
        };
        m.ProxiesReady = p.Sources.Count(s => ProxyBuilder.IsValid(p.Perf, s, p.Perf[s.Id], out _));
        return m;
    }

    /// <summary>Niveau de charge : 0 léger, 1 moyen, 2 lourd.</summary>
    public int Level
    {
        get
        {
            if (Clips > 150 || SourceHours > 2 || VideoTracks >= 4 || TotalGb > 60) return 2;
            if (Clips > 30 || MaxHeight >= 2160 || VideoTracks >= 3 || SourceHours > 0.75 || TotalGb > 15) return 1;
            return 0;
        }
    }

    public string LevelName => Level switch { 2 => "Lourd", 1 => "Moyen", _ => "Léger" };

    public string Describe() =>
        $"{Clips} clips · {VideoTracks} piste(s) vidéo · {Sources} source(s) · {SourceHours.ToString("0.0", CultureInfo.InvariantCulture)} h · " +
        $"{(MaxHeight > 0 ? MaxHeight + "p max" : "sans vidéo")} · {TotalGb.ToString("0.0", CultureInfo.InvariantCulture)} Go";
}

public sealed class BenchResult
{
    public double GrabMsOriginal { get; set; }
    public double GrabMsHw { get; set; }
    public double GrabMsProxy { get; set; }
    public bool HwWorks { get; set; }
    public double WriteMbPerSec { get; set; }
    public string Notes { get; set; } = "";
}

public sealed class Recommendation
{
    public PerfSettings Settings { get; set; } = new();
    public List<string> Changes { get; } = new();
    public bool WantProxies { get; set; }
    public string Summary { get; set; } = "";
}

/// <summary>Mesure le projet et la machine, puis recommande des réglages de performance.</summary>
public static class PerfAdvisor
{
    /// <summary>Choisit le dossier le plus rapide et le plus libre parmi les candidats.</summary>
    public static async Task<(string Dir, double MbPerSec)> BestFolderAsync(IEnumerable<string> candidates, long neededBytes, CancellationToken ct)
    {
        string best = "";
        double bestSpeed = 0;
        foreach (var dir in candidates.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (ProxyBuilder.FreeSpace(dir) < neededBytes) continue;
            var speed = await WriteSpeedAsync(dir, ct).ConfigureAwait(false);
            if (speed > bestSpeed * 1.15 || best.Length == 0 && speed > 0) { best = dir; bestSpeed = speed; }
        }
        return (best, bestSpeed);
    }

    public static async Task<double> WriteSpeedAsync(string dir, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var f = Path.Combine(dir, ".pfav_bench_" + Guid.NewGuid().ToString("N")[..6]);
            var buf = new byte[1 << 20];
            new Random(1).NextBytes(buf);
            var sw = Stopwatch.StartNew();
            await using (var fs = new FileStream(f, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.WriteThrough))
            {
                for (var i = 0; i < 48; i++) await fs.WriteAsync(buf, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }
            sw.Stop();
            try { File.Delete(f); } catch { }
            return 48.0 / Math.Max(0.001, sw.Elapsed.TotalSeconds);
        }
        catch { return 0; }
    }

    private static async Task<double> TimeGrabAsync(FfTools ff, string path, double t, int height, bool hw, CancellationToken ct)
    {
        var args = new List<string> { "-v", "error" };
        if (hw) args.AddRange(new[] { "-hwaccel", "auto" });
        args.AddRange(new[] { "-ss", Fmt.Sec(Math.Max(0, t)), "-i", path, "-frames:v", "1", "-vf", $"scale=-2:{height}", "-f", "null", "-" });
        var sw = Stopwatch.StartNew();
        var r = await ProcessRunner.RunAsync(ff.FfmpegPath, args, ct).ConfigureAwait(false);
        sw.Stop();
        return r.ExitCode == 0 ? sw.Elapsed.TotalMilliseconds : -1;
    }

    /// <summary>Mesure réelle : temps d'extraction d'une image (original, décodage matériel, proxy) sur la source la plus lourde du projet.</summary>
    public static async Task<BenchResult> BenchmarkAsync(FfTools ff, Project p, string proxyDirCandidate, CancellationToken ct)
    {
        var res = new BenchResult();
        var heaviest = p.Sources.Where(s => s.FirstVideo != null && File.Exists(s.Path))
            .OrderByDescending(s => (long)(s.FirstVideo!.Width) * s.FirstVideo.Height).FirstOrDefault();
        if (heaviest != null)
        {
            var t = Math.Max(0, heaviest.Duration * 0.4);
            res.GrabMsOriginal = await TimeGrabAsync(ff, heaviest.Path, t, p.Perf.PreviewHeight, false, ct).ConfigureAwait(false);
            res.GrabMsHw = await TimeGrabAsync(ff, heaviest.Path, t, p.Perf.PreviewHeight, true, ct).ConfigureAwait(false);
            res.HwWorks = res.GrabMsHw > 0;
            var pr = ProxyBuilder.PathIfValid(p.Perf, heaviest);
            if (pr != null) res.GrabMsProxy = await TimeGrabAsync(ff, pr, t, p.Perf.PreviewHeight, false, ct).ConfigureAwait(false);
        }
        else res.Notes = "Aucune source vidéo à mesurer.";
        if (!string.IsNullOrWhiteSpace(proxyDirCandidate)) res.WriteMbPerSec = await WriteSpeedAsync(proxyDirCandidate, ct).ConfigureAwait(false);
        return res;
    }

    /// <summary>Recommande des réglages à partir des métriques du projet, du matériel et de la mesure.</summary>
    public static Recommendation Recommend(Project p, ProjectMetrics m, HardwareProfile? hw, BenchResult? bench, string proxyDir)
    {
        var cur = p.Perf;
        var r = new Recommendation { Settings = cur.Clone() };
        var s = r.Settings;
        var cores = hw?.LogicalCores ?? Environment.ProcessorCount;
        var ramMb = hw?.TotalRamMb > 0 ? hw!.TotalRamMb : 8192;
        void Set<T>(string label, T from, T to, Action apply)
        {
            if (EqualityComparer<T>.Default.Equals(from, to)) return;
            apply();
            r.Changes.Add($"{label} : {from} → {to}");
        }

        // Proxys : indispensables dès que la source dépasse le 1080p ou que le projet grossit.
        var slowOriginal = bench is { GrabMsOriginal: > 350 };
        var wantProxy = m.VideoSources > 0 && (m.Level >= 1 || m.MaxHeight > 1080 || slowOriginal);
        r.WantProxies = wantProxy;
        Set("Proxys 540p", cur.ProxyEnabled, wantProxy || cur.ProxyEnabled, () => s.ProxyEnabled = wantProxy || cur.ProxyEnabled);
        s.ProxyHeight = 540;
        Set("Mode du proxy", cur.ProxyMode, m.Level >= 2 && !(bench is { WriteMbPerSec: > 0 and < 80 }) ? "intra" : (m.Level >= 2 ? "light" : cur.ProxyMode),
            () => s.ProxyMode = m.Level >= 2 && !(bench is { WriteMbPerSec: > 0 and < 80 }) ? "intra" : (m.Level >= 2 ? "light" : cur.ProxyMode));
        Set("Création automatique des proxys", cur.ProxyAuto, m.Level >= 2, () => s.ProxyAuto = m.Level >= 2);

        // Mémoire : cache d'images ≈ 3 à 8 % de la RAM, borné.
        var cacheMb = (int)Math.Clamp(ramMb * (m.Level + 1) / 40, 128, 2048);
        Set("Cache d'images (Mo)", cur.FrameCacheMb, cacheMb, () => s.FrameCacheMb = cacheMb);

        // Aperçus simultanés : selon les cœurs, 1 à 4.
        var jobs = Math.Clamp(cores / 4, 1, 4);
        if (m.Level == 0) jobs = Math.Min(jobs, 2);
        Set("Aperçus simultanés", cur.MaxPreviewJobs, jobs, () => s.MaxPreviewJobs = jobs);

        // Décodage matériel : seulement si la mesure le montre utile.
        var hwMode = hw != null && hw.HwAccels.Count > 0 && bench is { HwWorks: true } && bench.GrabMsHw > 0 && bench.GrabMsHw < bench.GrabMsOriginal * 0.9 ? "auto" : "none";
        if (bench == null) hwMode = cur.PreviewHwDecode;
        Set("Décodage matériel de l'aperçu", cur.PreviewHwDecode, hwMode, () => s.PreviewHwDecode = hwMode);

        // Définition de l'aperçu : on la baisse si l'original est lent et qu'il n'y a pas de proxy.
        var prevH = m.Level >= 2 ? 360 : (m.Level == 1 ? 540 : 540);
        if (slowOriginal && !wantProxy) prevH = 360;
        Set("Définition de l'aperçu", cur.PreviewHeight, prevH, () => s.PreviewHeight = prevH);

        // Annuler : profondeur selon la RAM et la taille du projet (snapshots compressés).
        var undo = m.Clips > 400 ? 40 : m.Clips > 150 ? 70 : 100;
        Set("Profondeur d'annulation", cur.UndoDepth, undo, () => s.UndoDepth = undo);

        // Proxys en parallèle & cœurs réservés.
        var proxyJobs = hw?.Has(VideoEncoder.Nvenc) == true ? Math.Min(2, Math.Max(1, cores / 6)) : 1;
        Set("Proxys créés en parallèle", cur.ProxyJobs, proxyJobs, () => s.ProxyJobs = proxyJobs);
        var reserve = Math.Clamp(cores / 4, 1, 4);
        Set("Cœurs laissés à l'application", cur.ReserveCores, reserve, () => s.ReserveCores = reserve);

        // Plafond disque : taille estimée des proxys (~ 2 % d'un 4K, 8 % d'un 1080p en intra), avec marge.
        var estGb = (int)Math.Ceiling(Math.Max(5, m.SourceHours * (s.ProxyMode == "intra" ? 4.0 : 1.2) * 1.5));
        Set("Plafond disque (Go)", cur.CacheMaxGb, estGb, () => s.CacheMaxGb = estGb);

        if (!string.IsNullOrWhiteSpace(proxyDir) && string.IsNullOrWhiteSpace(cur.ProxyDir))
        {
            s.ProxyDir = proxyDir;
            r.Changes.Add("Dossier des proxys : " + proxyDir);
        }

        r.Summary = r.Changes.Count == 0
            ? $"Projet {m.LevelName.ToLowerInvariant()} : les réglages actuels sont déjà adaptés."
            : $"Projet {m.LevelName.ToLowerInvariant()} ({m.Describe()}) : {r.Changes.Count} réglage(s) à ajuster.";
        return r;
    }

    public static void Apply(PerfSettings target, PerfSettings recommended)
    {
        // On copie les réglages, pas la liste des proxys existants.
        target.ProxyEnabled = recommended.ProxyEnabled; target.ProxyMode = recommended.ProxyMode;
        target.ProxyHeight = recommended.ProxyHeight; target.ProxyAuto = recommended.ProxyAuto;
        target.ProxyJobs = recommended.ProxyJobs; target.ReserveCores = recommended.ReserveCores;
        target.FrameCacheMb = recommended.FrameCacheMb; target.MaxPreviewJobs = recommended.MaxPreviewJobs;
        target.PreviewHwDecode = recommended.PreviewHwDecode; target.PreviewHeight = recommended.PreviewHeight;
        target.UndoDepth = recommended.UndoDepth; target.CacheMaxGb = recommended.CacheMaxGb;
        if (string.IsNullOrWhiteSpace(target.ProxyDir) && !string.IsNullOrWhiteSpace(recommended.ProxyDir))
        { target.ProxyDir = recommended.ProxyDir; target.ProxyDirConfirmed = true; }
    }
}
