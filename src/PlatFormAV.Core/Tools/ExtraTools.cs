using System.Diagnostics;

namespace PlatFormAV.Core.Tools;

/// <summary>Localise les outils portables complémentaires dans le dossier « codec » : Tesseract (OCR) et FFMS2 (décodeur).</summary>
public static class ExtraTools
{
    public static string TesseractDir(string codecDir) => Path.Combine(codecDir, "tesseract");
    public static string Ffms2Dir(string codecDir) => Path.Combine(codecDir, "ffms2");

    private static string FfmsLibName => OperatingSystem.IsWindows() ? "ffms2.dll" : OperatingSystem.IsMacOS() ? "libffms2.dylib" : "libffms2.so";

    /// <summary>Chemin de tesseract.exe : « codec/tesseract », « codec », puis le PATH (installation système).</summary>
    public static string? FindTesseract(string codecDir)
    {
        var exe = OperatingSystem.IsWindows() ? "tesseract.exe" : "tesseract";
        var dirs = new List<string> { TesseractDir(codecDir), codecDir };
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        foreach (var d in dirs)
        {
            try { var p = Path.Combine(d, exe); if (File.Exists(p)) return p; } catch { }
        }
        return null;
    }

    /// <summary>Dossier des langues (*.traineddata) à utiliser pour ce tesseract, ou null (valeur par défaut de l'outil).</summary>
    public static string? FindTessdata(string codecDir, string tesseractExe)
    {
        var cands = new[]
        {
            Path.Combine(TesseractDir(codecDir), "tessdata"),
            Path.Combine(Path.GetDirectoryName(tesseractExe) ?? "", "tessdata"),
        };
        foreach (var c in cands) if (Directory.Exists(c) && Directory.GetFiles(c, "*.traineddata").Length > 0) return c;
        return null;
    }

    public static IReadOnlyList<string> InstalledLanguages(string codecDir, string? tesseractExe)
    {
        tesseractExe ??= FindTesseract(codecDir);
        if (tesseractExe == null) return Array.Empty<string>();
        var dir = FindTessdata(codecDir, tesseractExe);
        if (dir == null) return Array.Empty<string>();
        return Directory.GetFiles(dir, "*.traineddata").Select(f => Path.GetFileNameWithoutExtension(f)).Where(n => n != "osd").OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    /// <summary>Chemin de la bibliothèque FFMS2 (ffms2.dll) si elle est présente.</summary>
    public static string? FindFfms2(string codecDir)
    {
        var dirs = new[] { Ffms2Dir(codecDir), codecDir, "/usr/lib/x86_64-linux-gnu", "/usr/lib", "/usr/local/lib" };
        foreach (var d in dirs)
        {
            try
            {
                if (!Directory.Exists(d)) continue;
                var p = Path.Combine(d, FfmsLibName);
                if (File.Exists(p)) return p;
                if (!OperatingSystem.IsWindows())
                {
                    var any = Directory.GetFiles(d, "libffms2.so*").FirstOrDefault();
                    if (any != null) return any;
                }
            }
            catch { }
        }
        return null;
    }

    public static string? TesseractVersion(string exe)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, "--version") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(8000);
            var first = o.Split('\n').FirstOrDefault(l => l.Contains("tesseract", StringComparison.OrdinalIgnoreCase));
            return first?.Replace("tesseract", "", StringComparison.OrdinalIgnoreCase).Trim();
        }
        catch { return null; }
    }

    /// <summary>Prépare Ffms2 si la bibliothèque est trouvée. Retourne la version ou null.</summary>
    public static string? EnableFfms2(string codecDir)
    {
        var lib = FindFfms2(codecDir);
        if (lib == null) return null;
        Ffms2.Configure(lib);
        return Ffms2.Available(out var v) ? v : null;
    }
}
