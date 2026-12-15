using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PlatFormAV.Core.Hardware;
using PlatFormAV.Core.Media;
using PlatFormAV.Core.Models;

namespace PlatFormAV.Core.Perf;

/// <summary>Création, validation et gestion de dossier des proxys d'aperçu.</summary>
public static class ProxyBuilder
{
    public static string FileNameFor(MediaSource s, int height, string mode)
    {
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s.Path.ToLowerInvariant())))[..8].ToLowerInvariant();
        var name = new string(Path.GetFileNameWithoutExtension(s.Path).Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());
        if (name.Length > 40) name = name[..40];
        return $"{name}_{hash}_{height}p_{mode}.mkv";
    }

    /// <summary>Arguments ffmpeg d'un proxy vidéo seule : basse définition, même cadence, image par image (« intra ») ou GOP court (« light »).</summary>
    public static string[] BuildArgs(MediaSource s, StreamInfo v, string output, int height, string mode, bool nvenc, int threads)
    {
        var fps = v.Fps > 0 ? Fmt.FpsRational(v.Fps) : "25";
        // compact : le plus petit (aperçu seulement) ; light : GOP court plus net ; intra : image par image (gros fichiers).
        var gop = mode switch { "intra" => "1", "light" => "12", _ => "15" };
        var q = mode switch { "intra" => "30", "light" => "32", _ => "35" };
        var a = new List<string> { "-y", "-hide_banner", "-nostats", "-progress", "pipe:1", "-i", s.Path, "-map", $"0:{v.Index}" };
        a.AddRange(new[] { "-vf", $"scale=-2:{height}:flags=bilinear,fps={fps},format=yuv420p" });
        if (nvenc)
            a.AddRange(new[] { "-c:v", "h264_nvenc", "-preset", "p1", "-rc", "constqp", "-qp", q, "-g", gop, "-bf", "0" });
        else
        {
            a.AddRange(new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", q, "-g", gop, "-bf", "0", "-sc_threshold", "0", "-tune", "fastdecode" });
            if (threads > 0) a.AddRange(new[] { "-threads", threads.ToString(CultureInfo.InvariantCulture) });
        }
        a.AddRange(new[] { "-an", "-sn", "-map_metadata", "-1", "-f", "matroska", output });
        return a.ToArray();
    }

    /// <summary>Le proxy est-il utilisable (fichier présent, source inchangée, même réglage) ?</summary>
    public static bool IsValid(PerfSettings perf, MediaSource s, ProxyEntry? e, out string path)
    {
        path = "";
        if (e == null || string.IsNullOrWhiteSpace(perf.ProxyDir)) return false;
        path = Path.Combine(perf.ProxyDir, e.FileName);
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length < 1024) return false;
            var fi = new FileInfo(s.Path);
            return fi.Exists && fi.Length == e.SrcSize && fi.LastWriteTimeUtc.Ticks == e.SrcMtimeTicks;
        }
        catch { return false; }
    }

    public static string? PathIfValid(PerfSettings perf, MediaSource s)
        => perf.ProxyEnabled && IsValid(perf, s, perf[s.Id], out var p) ? p : null;

    /// <summary>Crée le proxy (fichier temporaire puis renommage). Repli automatique NVENC → x264.</summary>
    public static async Task<ProxyEntry> CreateAsync(FfTools ff, HardwareProfile? hw, PerfSettings perf, MediaSource s,
        Action<double>? progress, CancellationToken ct)
    {
        var v = s.FirstVideo ?? throw new InvalidOperationException("La source n'a pas de flux vidéo.");
        if (string.IsNullOrWhiteSpace(perf.ProxyDir)) throw new InvalidOperationException("Dossier des proxys non défini.");
        Directory.CreateDirectory(perf.ProxyDir);
        var name = FileNameFor(s, perf.ProxyHeight, perf.ProxyMode);
        var final = Path.Combine(perf.ProxyDir, name);
        var tmp = final + ".part";
        var useNvenc = hw?.Has(VideoEncoder.Nvenc) == true && ff.FfmpegPath.Length > 0;
        var threads = Math.Max(1, (hw?.LogicalCores ?? Environment.ProcessorCount) - Math.Max(0, perf.ReserveCores));

        async Task<ProcResult> Run(bool nv)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return await ProcessRunner.RunAsync(ff.FfmpegPath, BuildArgs(s, v, tmp, perf.ProxyHeight, perf.ProxyMode, nv, threads), ct,
                onStdout: line =>
                {
                    if (progress != null && line.StartsWith("out_time_us=", StringComparison.Ordinal)
                        && long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && s.Duration > 0)
                        progress(Math.Clamp(us / 1e6 / s.Duration, 0, 1));
                },
                priority: System.Diagnostics.ProcessPriorityClass.BelowNormal).ConfigureAwait(false);
        }

        var r = await Run(useNvenc).ConfigureAwait(false);
        if ((r.ExitCode != 0 || !File.Exists(tmp)) && useNvenc && !ct.IsCancellationRequested)
            r = await Run(false).ConfigureAwait(false);
        if (r.ExitCode != 0 || !File.Exists(tmp))
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Création du proxy impossible : " + r.StdErr.Trim().Split('\n').LastOrDefault());
        }
        if (File.Exists(final)) File.Delete(final);
        File.Move(tmp, final);

        var probe = await MediaProbe.ProbeAsync(ff, final, ct).ConfigureAwait(false);
        var fi = new FileInfo(s.Path);
        progress?.Invoke(1);
        return new ProxyEntry
        {
            SourceId = s.Id, FileName = name, Height = perf.ProxyHeight, Mode = perf.ProxyMode,
            SrcSize = fi.Length, SrcMtimeTicks = fi.LastWriteTimeUtc.Ticks, Start = probe.StartTime,
        };
    }

    public static long DirSize(string dir)
    {
        try { return Directory.Exists(dir) ? new DirectoryInfo(dir).EnumerateFiles("*.mkv").Sum(f => f.Length) : 0; }
        catch { return 0; }
    }

    public static long FreeSpace(string dir)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(string.IsNullOrWhiteSpace(dir) ? Path.GetTempPath() : dir));
            return root != null ? new DriveInfo(root).AvailableFreeSpace : 0;
        }
        catch { return 0; }
    }

    /// <summary>Redirige : le dossier a déjà été déplacé à la main ; on garde les entrées dont le fichier existe dans le nouveau dossier.</summary>
    public static int Redirect(PerfSettings perf, string newDir)
    {
        perf.ProxyDir = newDir;
        perf.ProxyDirConfirmed = true;
        var found = 0;
        foreach (var e in perf.Proxies.ToList())
        {
            if (File.Exists(Path.Combine(newDir, e.FileName))) found++;
            else perf.Proxies.Remove(e);
        }
        return found;
    }

    /// <summary>Transfère les proxys vers un autre dossier/disque (copie, vérification, puis suppression de l'ancien). Renvoie le nombre de fichiers déplacés.</summary>
    public static async Task<int> TransferAsync(PerfSettings perf, string newDir, Action<double>? progress, CancellationToken ct)
    {
        var old = perf.ProxyDir;
        Directory.CreateDirectory(newDir);
        var moved = 0;
        if (!string.IsNullOrWhiteSpace(old) && Directory.Exists(old)
            && !string.Equals(Path.GetFullPath(old).TrimEnd('\\', '/'), Path.GetFullPath(newDir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
        {
            var files = perf.Proxies.Select(e => e.FileName).Where(n => File.Exists(Path.Combine(old, n))).ToList();
            for (var i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var src = Path.Combine(old, files[i]);
                var dst = Path.Combine(newDir, files[i]);
                await using (var a = File.OpenRead(src))
                await using (var b = File.Create(dst))
                    await a.CopyToAsync(b, 1 << 20, ct).ConfigureAwait(false);
                if (new FileInfo(dst).Length != new FileInfo(src).Length) throw new IOException("Copie incomplète : " + files[i]);
                File.Delete(src);
                moved++;
                progress?.Invoke((i + 1.0) / files.Count);
            }
        }
        perf.ProxyDir = newDir;
        perf.ProxyDirConfirmed = true;
        return moved;
    }

    public static int DeleteAll(PerfSettings perf)
    {
        var n = 0;
        foreach (var e in perf.Proxies)
        {
            try { var p = Path.Combine(perf.ProxyDir, e.FileName); if (File.Exists(p)) { File.Delete(p); n++; } } catch { }
        }
        perf.Proxies.Clear();
        return n;
    }

    public static void Delete(PerfSettings perf, string sourceId)
    {
        var e = perf[sourceId];
        if (e == null) return;
        try { var p = Path.Combine(perf.ProxyDir, e.FileName); if (File.Exists(p)) File.Delete(p); } catch { }
        perf.Proxies.Remove(e);
    }
}
