using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using PlatFormAV.Core.Update;

namespace PlatFormAV.Core.Tools;

/// <summary>État d'un outil complémentaire pour l'affichage dans les paramètres.</summary>
public sealed record ToolStatus(string Name, bool Installed, string Version, string Location);

/// <summary>
/// Installation et mise à jour portables de FFMS2 et de Tesseract dans le dossier « codec ».
/// L'extraction des archives 7z est fournie par l'application (<see cref="SevenZipExtractor"/>), le cœur restant sans dépendance.
/// Les fichiers peuvent aussi être déposés à la main : codec/ffms2/ffms2.dll, codec/tesseract/tesseract.exe + tessdata/.
/// </summary>
public static class ExtraToolsInstaller
{
    public const string Ffms2Repo = "FFMS/ffms2";
    public const string TesseractIndexUrl = "https://digi.bib.uni-mannheim.de/tesseract/";
    public const string TessdataUrl = "https://github.com/tesseract-ocr/tessdata_fast/raw/main/";

    /// <summary>(archive 7z, dossier de destination) → extraction. Fournie par l'application.</summary>
    public static Func<string, string, CancellationToken, Task>? SevenZipExtractor { get; set; }

    private static string Stamp(string dir) => Path.Combine(dir, "version.txt");

    private static string? ReadStamp(string dir)
    {
        try { return File.Exists(Stamp(dir)) ? File.ReadAllText(Stamp(dir)).Trim() : null; } catch { return null; }
    }

    public static ToolStatus Ffms2Status(string codecDir)
    {
        var lib = ExtraTools.FindFfms2(codecDir);
        if (lib == null) return new ToolStatus("FFMS2", false, "", "");
        var stamp = ReadStamp(ExtraTools.Ffms2Dir(codecDir));
        string ver;
        try { ver = ExtraTools.EnableFfms2(codecDir) is { } v ? v : (stamp ?? "?"); } catch { ver = stamp ?? "?"; }
        return new ToolStatus("FFMS2", true, stamp != null ? $"{ver} ({stamp})" : ver, lib);
    }

    public static ToolStatus TesseractStatus(string codecDir)
    {
        var exe = ExtraTools.FindTesseract(codecDir);
        if (exe == null) return new ToolStatus("Tesseract", false, "", "");
        var langs = ExtraTools.InstalledLanguages(codecDir, exe);
        var v = ExtraTools.TesseractVersion(exe) ?? "?";
        return new ToolStatus("Tesseract", true, $"{v} · langues : {(langs.Count == 0 ? "défaut" : string.Join(", ", langs))}", exe);
    }

    // ---------------------------------------------------------------- FFMS2

    /// <summary>Retourne la version à installer si FFMS2 est absent ou plus ancien (ou si force).</summary>
    public static async Task<UpdateInfo?> CheckFfms2Async(string codecDir, bool force, CancellationToken ct = default)
    {
        var info = await GitHubReleases.LatestAsync(Ffms2Repo, ct).ConfigureAwait(false);
        if (info == null) return null;
        var stamp = ReadStamp(ExtraTools.Ffms2Dir(codecDir));
        var present = ExtraTools.FindFfms2(codecDir) != null && File.Exists(Path.Combine(ExtraTools.Ffms2Dir(codecDir), "ffms2.dll"));
        if (!force && present && stamp == info.Tag) return null;
        return info;
    }

    /// <summary>Choisit l'archive Windows 64 bits : build MSVC de préférence, puis tout .7z / .zip « msvc » ou « icl ».</summary>
    public static ReleaseAsset? PickFfms2Asset(IEnumerable<ReleaseAsset> assets)
    {
        var list = assets.Where(a => a.Name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) || a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToList();
        bool Is(ReleaseAsset a, string k) => a.Name.Contains(k, StringComparison.OrdinalIgnoreCase);
        return list.FirstOrDefault(a => Is(a, "msvc") && !Is(a, "sdk") && !Is(a, "debug"))
               ?? list.FirstOrDefault(a => Is(a, "icl") && !Is(a, "sdk") && !Is(a, "debug"))
               ?? list.FirstOrDefault(a => Is(a, "win") && !Is(a, "sdk"));
    }

    public static async Task InstallFfms2Async(UpdateInfo info, string codecDir, IProgress<double>? progress, CancellationToken ct = default)
    {
        var asset = PickFfms2Asset(info.Assets) ?? throw new InvalidOperationException(
            $"La version {info.Tag} de FFMS2 ne contient pas d'archive Windows reconnue. Déposez ffms2.dll à la main dans « codec\\ffms2 ».");
        var tmp = Path.Combine(Path.GetTempPath(), "pfav_ffms2_" + Guid.NewGuid().ToString("N")[..6] + Path.GetExtension(asset.Name));
        var staging = Path.Combine(Path.GetTempPath(), "pfav_ffms2_stage_" + Guid.NewGuid().ToString("N")[..6]);
        try
        {
            await GitHubReleases.DownloadFileAsync(asset.Url, tmp, new Progress<double>(p => progress?.Report(p * 0.8)), ct).ConfigureAwait(false);
            Directory.CreateDirectory(staging);
            await ExtractAsync(tmp, staging, ct).ConfigureAwait(false);
            var dlls = Directory.EnumerateFiles(staging, "ffms2.dll", SearchOption.AllDirectories).ToList();
            var dll = dlls.FirstOrDefault(f => f.Contains($"{Path.DirectorySeparatorChar}x64{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                      ?? dlls.FirstOrDefault(f => !f.Contains("x86", StringComparison.OrdinalIgnoreCase))
                      ?? throw new InvalidDataException("ffms2.dll (64 bits) introuvable dans l'archive.");
            var dst = Ffms2Install(codecDir);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            ReplaceFile(dll, dst);
            File.WriteAllText(Stamp(ExtraTools.Ffms2Dir(codecDir)), info.Tag);
            progress?.Report(1);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
            try { Directory.Delete(staging, true); } catch { }
        }
    }

    private static string Ffms2Install(string codecDir) => Path.Combine(ExtraTools.Ffms2Dir(codecDir), "ffms2.dll");

    // ------------------------------------------------------------ Tesseract

    /// <summary>Trouve dans la page d'index de l'Université de Mannheim le dernier installateur 64 bits.</summary>
    public static (string Name, string Url)? PickTesseractInstaller(string indexHtml, string baseUrl = TesseractIndexUrl)
    {
        var best = Regex.Matches(indexHtml, @"tesseract-ocr-w64-setup-v?(\d+(?:\.\d+)+)\.exe", RegexOptions.IgnoreCase)
            .Select(m => (Name: m.Value, Ver: ParseVersion(m.Groups[1].Value)))
            .Distinct()
            .OrderByDescending(x => x.Ver)
            .FirstOrDefault();
        return best.Name == null ? null : (best.Name, baseUrl + best.Name);
    }

    private static Version ParseVersion(string s)
    {
        var parts = s.Split('.').Select(p => int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0).ToList();
        while (parts.Count < 4) parts.Add(0);
        return new Version(parts[0], parts[1], parts[2], parts[3]);
    }

    public static async Task<string?> LatestTesseractNameAsync(CancellationToken ct = default)
    {
        var html = await GitHubReleases.DownloadTextAsync(TesseractIndexUrl, ct).ConfigureAwait(false);
        return PickTesseractInstaller(html)?.Name;
    }

    public static async Task<bool> TesseractUpdateAvailableAsync(string codecDir, CancellationToken ct = default)
    {
        var latest = await LatestTesseractNameAsync(ct).ConfigureAwait(false);
        if (latest == null) return false;
        return ExtraTools.FindTesseract(codecDir) == null || ReadStamp(ExtraTools.TesseractDir(codecDir)) != latest;
    }

    /// <summary>
    /// Installe Tesseract dans « codec/tesseract ». L'installateur est ouvert comme une archive avec 7-Zip s'il est présent
    /// (aucun droit administrateur) ; sinon il est exécuté en mode silencieux dans ce dossier (Windows demande alors l'autorisation).
    /// </summary>
    public static async Task InstallTesseractAsync(string codecDir, IEnumerable<string> languages, IProgress<double>? progress, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Installation automatique de Tesseract : Windows uniquement.");
        var html = await GitHubReleases.DownloadTextAsync(TesseractIndexUrl, ct).ConfigureAwait(false);
        var pick = PickTesseractInstaller(html) ?? throw new InvalidOperationException("Aucun installateur Tesseract trouvé sur " + TesseractIndexUrl);
        var dest = ExtraTools.TesseractDir(codecDir);
        // Nom unique : un installateur resté ouvert par une tentative précédente verrouillerait l'ancien fichier.
        var tmp = Path.Combine(Path.GetTempPath(), "pfav_" + Guid.NewGuid().ToString("N")[..6] + "_" + pick.Name);
        try
        {
            await GitHubReleases.DownloadFileAsync(pick.Url, tmp, new Progress<double>(p => progress?.Report(p * 0.6)), ct).ConfigureAwait(false);
            Directory.CreateDirectory(dest);
            var sevenZip = FindSevenZip(codecDir);
            if (sevenZip != null)
            {
                var r = await Media.ProcessRunner.RunAsync(sevenZip, new[] { "x", "-y", "-aoa", "-o" + dest, tmp }, ct).ConfigureAwait(false);
                if (r.ExitCode > 1) throw new InvalidOperationException("7-Zip n'a pas pu ouvrir l'installateur : " + r.StdErr.Trim());
            }
            else
            {
                // /D doit être le dernier argument et sans guillemets.
                var psi = new ProcessStartInfo(tmp) { Arguments = "/S /D=" + dest, UseShellExecute = true, Verb = "runas" };
                try
                {
                    using var p = Process.Start(psi)!;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromMinutes(5));
                    try { await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new InvalidOperationException("L'installateur de Tesseract ne répond pas (fenêtre d'autorisation Windows cachée ?). Fermez-le dans le Gestionnaire des tâches puis réessayez."); }
                }
                catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException("Installation annulée (autorisation Windows refusée)."); }
            }
            foreach (var junk in new[] { "uninstall.exe", "Uninstall.exe" })
                try { File.Delete(Path.Combine(dest, junk)); } catch { }
            if (!File.Exists(Path.Combine(dest, "tesseract.exe")))
            {
                var found = Directory.EnumerateFiles(dest, "tesseract.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (found == null) throw new InvalidDataException("tesseract.exe introuvable après installation.");
                FlattenInto(Path.GetDirectoryName(found)!, dest);
            }
            progress?.Report(0.7);
            await EnsureTessdataAsync(codecDir, languages.Prepend("eng").Distinct(), new Progress<double>(p => progress?.Report(0.7 + p * 0.3)), ct).ConfigureAwait(false);
            File.WriteAllText(Stamp(dest), pick.Name);
            progress?.Report(1);
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    /// <summary>Télécharge les langues manquantes (modèles « fast ») dans codec/tesseract/tessdata.</summary>
    public static async Task EnsureTessdataAsync(string codecDir, IEnumerable<string> languages, IProgress<double>? progress, CancellationToken ct = default)
    {
        var dir = Path.Combine(ExtraTools.TesseractDir(codecDir), "tessdata");
        Directory.CreateDirectory(dir);
        var todo = languages.Where(l => Regex.IsMatch(l, @"^[a-z_]{3,12}$") && !File.Exists(Path.Combine(dir, l + ".traineddata"))).ToList();
        for (var i = 0; i < todo.Count; i++)
        {
            var tmp = Path.Combine(dir, todo[i] + ".traineddata.part");
            try
            {
                await GitHubReleases.DownloadFileAsync(TessdataUrl + todo[i] + ".traineddata", tmp, null, ct).ConfigureAwait(false);
                if (new FileInfo(tmp).Length < 10_000) throw new InvalidDataException("langue " + todo[i] + " invalide");
                File.Move(tmp, Path.Combine(dir, todo[i] + ".traineddata"), true);
            }
            finally { try { File.Delete(tmp); } catch { } }
            progress?.Report((i + 1.0) / todo.Count);
        }
    }

    // --------------------------------------------------------------- outils

    public static string? FindSevenZip(string codecDir)
    {
        var cands = new List<string>
        {
            Path.Combine(codecDir, "7z.exe"), Path.Combine(ExtraTools.TesseractDir(codecDir), "7z.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe"),
        };
        cands.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(d => Path.Combine(d, "7z.exe")));
        return cands.FirstOrDefault(c => { try { return File.Exists(c); } catch { return false; } });
    }

    private static async Task ExtractAsync(string archive, string dest, CancellationToken ct)
    {
        if (archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) { AppUpdater.ExtractSafe(archive, dest); return; }
        if (SevenZipExtractor != null) { await SevenZipExtractor(archive, dest, ct).ConfigureAwait(false); return; }
        var sz = FindSevenZip(AppContext.BaseDirectory) ?? throw new InvalidOperationException("Extraction .7z indisponible.");
        var r = await Media.ProcessRunner.RunAsync(sz, new[] { "x", "-y", "-o" + dest, archive }, ct).ConfigureAwait(false);
        if (r.ExitCode > 1) throw new InvalidOperationException("Extraction impossible : " + r.StdErr.Trim());
    }

    private static void ReplaceFile(string src, string dst)
    {
        if (File.Exists(dst))
        {
            var old = dst + ".old";
            try { if (File.Exists(old)) File.Delete(old); } catch { }
            try { File.Move(dst, old, true); } catch { }
        }
        File.Copy(src, dst, true);
    }

    private static void FlattenInto(string from, string to)
    {
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(from, f);
            var d = Path.Combine(to, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(d)!);
            File.Copy(f, d, true);
        }
    }

    /// <summary>Extraction d'un .7z avec protection contre les chemins sortant du dossier (utilisée par les fournisseurs d'extracteur).</summary>
    public static string SafeCombine(string root, string entryName)
    {
        var full = Path.GetFullPath(Path.Combine(root, entryName.Replace('/', Path.DirectorySeparatorChar)));
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Chemin dangereux dans l'archive : " + entryName);
        return full;
    }
}
