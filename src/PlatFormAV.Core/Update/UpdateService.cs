using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PlatFormAV.Core.Update;

public readonly record struct SemVer(int Major, int Minor, int Patch) : IComparable<SemVer>
{
    public static bool TryParse(string? text, out SemVer v)
    {
        v = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = Regex.Match(text.Trim(), @"^[vV]?(\d+)(?:\.(\d+))?(?:\.(\d+))?");
        if (!m.Success) return false;
        v = new SemVer(
            int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
            m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0,
            m.Groups[3].Success ? int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0);
        return true;
    }

    public int CompareTo(SemVer o) =>
        Major != o.Major ? Major.CompareTo(o.Major) : Minor != o.Minor ? Minor.CompareTo(o.Minor) : Patch.CompareTo(o.Patch);

    public override string ToString() => $"{Major}.{Minor}.{Patch}";
}

public sealed class ReleaseAsset
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public long Size { get; set; }
}

public sealed class UpdateInfo
{
    public string Tag { get; set; } = "";
    public SemVer Version { get; set; }
    public string Notes { get; set; } = "";
    public string PageUrl { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public List<ReleaseAsset> Assets { get; set; } = new();
}

public static class GitHubReleases
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PlatFormAV", "1.0"));
        c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return c;
    }

    public static async Task<UpdateInfo?> LatestAsync(string repo, CancellationToken ct = default)
    {
        using var resp = await Http.GetAsync($"https://api.github.com/repos/{repo}/releases/latest", ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null; // aucune release publiée
        resp.EnsureSuccessStatusCode();
        return ParseRelease(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    public static async Task<UpdateInfo?> ByTagAsync(string repo, string tag, CancellationToken ct = default)
    {
        try
        {
            using var resp = await Http.GetAsync($"https://api.github.com/repos/{repo}/releases/tags/{tag}", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            return ParseRelease(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (HttpRequestException) { return null; }
    }

    public static UpdateInfo ParseRelease(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var info = new UpdateInfo
        {
            Tag = r.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "",
            Notes = r.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "",
            PageUrl = r.TryGetProperty("html_url", out var h) ? h.GetString() ?? "" : "",
            UpdatedAt = r.TryGetProperty("published_at", out var pa) && pa.ValueKind == JsonValueKind.String ? pa.GetString() ?? "" : "",
        };
        SemVer.TryParse(info.Tag, out var v);
        info.Version = v;
        if (r.TryGetProperty("assets", out var assets))
            foreach (var a in assets.EnumerateArray())
                info.Assets.Add(new ReleaseAsset
                {
                    Name = a.GetProperty("name").GetString() ?? "",
                    Url = a.GetProperty("browser_download_url").GetString() ?? "",
                    Size = a.TryGetProperty("size", out var sz) ? sz.GetInt64() : 0,
                });
        return info;
    }

    public static async Task<string> DownloadTextAsync(string url, CancellationToken ct = default) =>
        await Http.GetStringAsync(url, ct).ConfigureAwait(false);

    public static async Task DownloadFileAsync(string url, string dest, IProgress<double>? progress, CancellationToken ct = default)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? -1;
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = File.Create(dest);
        var buf = new byte[1 << 16];
        long read = 0;
        int n;
        while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            read += n;
            if (total > 0) progress?.Report((double)read / total);
        }
    }

    public static string Sha256Of(string file)
    {
        using var s = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }

    /// <summary>Extrait le hash attendu d'un fichier « sha256sum » (formats « hash  nom » ou « hash nom »).</summary>
    public static string? ExpectedHash(string checksumText, string fileName)
    {
        foreach (var line in checksumText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var m = Regex.Match(line.Trim(), @"^([0-9a-fA-F]{64})\s+\*?(.+)$");
            if (m.Success && Path.GetFileName(m.Groups[2].Value.Trim()) == fileName) return m.Groups[1].Value.ToLowerInvariant();
        }
        // fichier .sha256 ne contenant que le hash
        var only = Regex.Match(checksumText.Trim(), @"^([0-9a-fA-F]{64})\s*$");
        return only.Success ? only.Groups[1].Value.ToLowerInvariant() : null;
    }
}

public static class AppUpdater
{
    public const string AssetName = "PlatFormAV-win-x64.zip";

    public static SemVer CurrentVersion()
    {
        var v = typeof(AppUpdater).Assembly.GetName().Version;
        return v == null ? new SemVer(0, 0, 0) : new SemVer(v.Major, v.Minor, Math.Max(0, v.Build));
    }

    public static async Task<UpdateInfo?> CheckAsync(string repo, CancellationToken ct = default)
    {
        var info = await GitHubReleases.LatestAsync(repo, ct).ConfigureAwait(false);
        if (info == null) return null;
        return info.Version.CompareTo(CurrentVersion()) > 0 ? info : null;
    }

    /// <summary>Télécharge l'archive de la version et vérifie son SHA-256 (fichier .sha256 obligatoire).</summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<double>? progress, CancellationToken ct = default)
    {
        var zip = info.Assets.FirstOrDefault(a => a.Name.Equals(AssetName, StringComparison.OrdinalIgnoreCase))
                  ?? throw new InvalidOperationException($"La release {info.Tag} ne contient pas {AssetName}.");
        var sum = info.Assets.FirstOrDefault(a => a.Name.Equals(AssetName + ".sha256", StringComparison.OrdinalIgnoreCase))
                  ?? throw new InvalidOperationException("Somme de contrôle SHA-256 absente de la release : mise à jour refusée.");

        var dest = Path.Combine(Path.GetTempPath(), "pfav_update_" + info.Tag + ".zip");
        await GitHubReleases.DownloadFileAsync(zip.Url, dest, progress, ct).ConfigureAwait(false);
        var expected = GitHubReleases.ExpectedHash(await GitHubReleases.DownloadTextAsync(sum.Url, ct).ConfigureAwait(false), AssetName);
        var actual = GitHubReleases.Sha256Of(dest);
        if (expected == null || !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(dest);
            throw new InvalidOperationException("Somme de contrôle invalide : l'archive téléchargée est rejetée.");
        }
        return dest;
    }

    /// <summary>
    /// Installe l'archive dans le dossier de l'application. Windows autorise à renommer un exe en cours
    /// d'exécution : l'ancien fichier devient *.old (supprimé au prochain lancement), le nouveau prend sa place.
    /// </summary>
    public static void Install(string zipPath, string appDir)
    {
        var staging = Path.Combine(Path.GetTempPath(), "pfav_stage_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            ExtractSafe(zipPath, staging);
            foreach (var file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(staging, file);
                // Le dossier codec (FFmpeg) a son propre circuit de mise à jour.
                if (rel.StartsWith("codec" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                var target = Path.Combine(appDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (File.Exists(target))
                {
                    var old = target + ".old";
                    if (File.Exists(old)) { try { File.Delete(old); } catch { } }
                    File.Move(target, old, overwrite: true);
                }
                File.Copy(file, target, overwrite: true);
            }
        }
        finally
        {
            try { Directory.Delete(staging, true); } catch { }
        }
    }

    public static void CleanupOld(string appDir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(appDir, "*.old", SearchOption.AllDirectories))
                try { File.Delete(f); } catch { }
        }
        catch { }
    }

    /// <summary>Extraction avec protection contre les chemins « ../ » (zip slip).</summary>
    public static void ExtractSafe(string zipPath, string destDir)
    {
        Directory.CreateDirectory(destDir);
        var root = Path.GetFullPath(destDir) + Path.DirectorySeparatorChar;
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var e in zip.Entries)
        {
            var full = Path.GetFullPath(Path.Combine(destDir, e.FullName));
            if (!full.StartsWith(root, StringComparison.Ordinal))
                throw new InvalidDataException("Archive invalide (chemin hors dossier).");
            if (e.FullName.EndsWith('/') || e.FullName.EndsWith('\\')) { Directory.CreateDirectory(full); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            e.ExtractToFile(full, overwrite: true);
        }
    }

    public static void Restart()
    {
        var exe = Environment.ProcessPath;
        if (exe != null) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
    }
}

/// <summary>Mise à jour des binaires FFmpeg (dossier « codec ») depuis les builds BtbN publiés sur GitHub.</summary>
public static class FfmpegUpdater
{
    public const string Repo = "BtbN/FFmpeg-Builds";
    public const string AssetName = "ffmpeg-master-latest-win64-gpl.zip";

    /// <summary>Archive « master-latest » si elle existe, sinon la build GPL statique 64 bits la plus récente (hors « shared »).</summary>
    public static ReleaseAsset? PickAsset(IEnumerable<ReleaseAsset> assets)
    {
        var l = assets.ToList();
        return l.FirstOrDefault(a => a.Name == AssetName)
               ?? l.Where(a => a.Name.StartsWith("ffmpeg-", StringComparison.OrdinalIgnoreCase) && a.Name.EndsWith("-win64-gpl.zip", StringComparison.OrdinalIgnoreCase))
                   .OrderByDescending(a => a.Name.Contains("master", StringComparison.OrdinalIgnoreCase)).ThenByDescending(a => a.Name, StringComparer.Ordinal).FirstOrDefault();
    }

    private static string StampFile(string codecDir) => Path.Combine(codecDir, "version.txt");

    public static string? InstalledStamp(string codecDir)
    {
        try { return File.Exists(StampFile(codecDir)) ? File.ReadAllText(StampFile(codecDir)).Trim() : null; }
        catch { return null; }
    }

    public static async Task<UpdateInfo?> CheckAsync(string codecDir, bool force, CancellationToken ct = default)
    {
        var info = await GitHubReleases.ByTagAsync(Repo, "latest", ct).ConfigureAwait(false)
                   ?? await GitHubReleases.LatestAsync(Repo, ct).ConfigureAwait(false);
        if (info == null) return null;
        // La release « latest » de BtbN est une release glissante : on compare la date de publication.
        var stamp = InstalledStamp(codecDir);
        if (!force && stamp != null && string.CompareOrdinal(info.UpdatedAt, stamp) <= 0) return null;
        return info;
    }

    public static async Task InstallAsync(UpdateInfo info, string codecDir, IProgress<double>? progress, CancellationToken ct = default)
    {
        var zipAsset = PickAsset(info.Assets)
                       ?? throw new InvalidOperationException($"Archive FFmpeg Windows 64 bits (GPL) introuvable dans la release {info.Tag} de {Repo}.");
        var sumAsset = info.Assets.FirstOrDefault(a => a.Name == "checksums.sha256")
                       ?? throw new InvalidOperationException("checksums.sha256 absent : installation refusée.");

        var tmpZip = Path.Combine(Path.GetTempPath(), "pfav_ffmpeg_" + Guid.NewGuid().ToString("N")[..6] + ".zip");
        var staging = Path.Combine(Path.GetTempPath(), "pfav_ffstage_" + Guid.NewGuid().ToString("N")[..6]);
        try
        {
            await GitHubReleases.DownloadFileAsync(zipAsset.Url, tmpZip, progress, ct).ConfigureAwait(false);
            var expected = GitHubReleases.ExpectedHash(await GitHubReleases.DownloadTextAsync(sumAsset.Url, ct).ConfigureAwait(false), zipAsset.Name);
            if (expected == null || !string.Equals(expected, GitHubReleases.Sha256Of(tmpZip), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Somme de contrôle FFmpeg invalide : archive rejetée.");

            AppUpdater.ExtractSafe(tmpZip, staging);
            Directory.CreateDirectory(codecDir);
            var found = 0;
            foreach (var name in new[] { "ffmpeg.exe", "ffprobe.exe", "ffplay.exe" })
            {
                var src = Directory.EnumerateFiles(staging, name, SearchOption.AllDirectories).FirstOrDefault();
                if (src == null) continue;
                var dst = Path.Combine(codecDir, name);
                if (File.Exists(dst))
                {
                    var old = dst + ".old";
                    try { if (File.Exists(old)) File.Delete(old); } catch { }
                    try { File.Move(dst, old, overwrite: true); } catch { }
                }
                File.Copy(src, dst, overwrite: true);
                found++;
            }
            if (found < 2) throw new InvalidDataException("ffmpeg.exe / ffprobe.exe introuvables dans l'archive.");
            File.WriteAllText(StampFile(codecDir), info.UpdatedAt);
        }
        finally
        {
            try { File.Delete(tmpZip); } catch { }
            try { Directory.Delete(staging, true); } catch { }
        }
    }
}
