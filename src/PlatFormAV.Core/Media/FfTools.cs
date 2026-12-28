using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PlatFormAV.Core.Media;

/// <summary>Localise ffmpeg/ffprobe/ffplay : dossier "codec" à côté de l'exe, dossier choisi, ou PATH.</summary>
public sealed class FfTools
{
    public string FfmpegPath { get; init; } = "";
    public string FfprobePath { get; init; } = "";
    public string? FfplayPath { get; init; }
    public string Version { get; private set; } = "";
    public int MajorVersion { get; private set; }
    /// <summary>Le build contient libsoxr (rééchantillonnage audio de haute qualité).</summary>
    public bool HasSoxr { get; private set; }

    public static string ExeName(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    public static string DefaultCodecDir => Path.Combine(AppContext.BaseDirectory, "codec");

    public static FfTools? Locate(string? overrideDir = null)
    {
        var dirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(overrideDir)) dirs.Add(overrideDir);
        dirs.Add(DefaultCodecDir);
        dirs.Add(AppContext.BaseDirectory);
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        dirs.AddRange(path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));

        foreach (var d in dirs)
        {
            try
            {
                var ff = Path.Combine(d, ExeName("ffmpeg"));
                var fp = Path.Combine(d, ExeName("ffprobe"));
                if (File.Exists(ff) && File.Exists(fp))
                {
                    var play = Path.Combine(d, ExeName("ffplay"));
                    var tools = new FfTools { FfmpegPath = ff, FfprobePath = fp, FfplayPath = File.Exists(play) ? play : null };
                    tools.ReadVersion();
                    return tools;
                }
            }
            catch { /* dossier invalide dans le PATH */ }
        }
        return null;
    }

    private void ReadVersion()
    {
        try
        {
            var psi = new ProcessStartInfo(FfmpegPath, "-version")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            var all = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            var first = all.Split('\n', 2)[0];
            HasSoxr = all.Contains("--enable-libsoxr", StringComparison.Ordinal);
            var m = Regex.Match(first, @"version\s+(\S+)");
            if (m.Success)
            {
                Version = m.Groups[1].Value;
                var mm = Regex.Match(Version, @"^[nN]?(\d+)");
                if (mm.Success) MajorVersion = int.Parse(mm.Groups[1].Value, CultureInfo.InvariantCulture);
            }
        }
        catch { /* version inconnue */ }
    }
}

public sealed record ProcResult(int ExitCode, string StdOut, string StdErr);

public static class ProcessRunner
{
    public static async Task<ProcResult> RunAsync(
        string file,
        IEnumerable<string> args,
        CancellationToken ct = default,
        Action<string>? onStdout = null,
        Action<string>? onStderr = null,
        ProcessPriorityClass? priority = null,
        string? workingDir = null)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (!string.IsNullOrEmpty(workingDir)) psi.WorkingDirectory = workingDir;
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var so = new StringBuilder();
        var se = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) { so.AppendLine(e.Data); onStdout?.Invoke(e.Data); } };
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (se) { se.AppendLine(e.Data); if (se.Length > 200_000) se.Remove(0, 100_000); }
            onStderr?.Invoke(e.Data);
        };

        p.Start();
        try { if (priority.HasValue) p.PriorityClass = priority.Value; } catch { /* non critique */ }
        try { p.StandardInput.Close(); } catch { }
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        using var reg = ct.Register(() =>
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        });

        await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new ProcResult(p.ExitCode, so.ToString(), se.ToString());
    }
}

public static class Fmt
{
    public static string Sec(double s) => s.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>Cadence rationnelle exacte pour ffmpeg (23.976 → 24000/1001, 29.97 → 30000/1001, 59.94 → 60000/1001).</summary>
    public static string FpsRational(double fps)
    {
        foreach (var (v, r) in new[] { (23.976, "24000/1001"), (29.97, "30000/1001"), (47.952, "48000/1001"), (59.94, "60000/1001"), (119.88, "120000/1001") })
            if (Math.Abs(fps - v) < 0.005) return r;
        return Math.Abs(fps - Math.Round(fps)) < 1e-6 ? ((int)Math.Round(fps)).ToString(CultureInfo.InvariantCulture) : fps.ToString("0.###", CultureInfo.InvariantCulture);
    }

    /// <summary>Lit « hh:mm:ss:ff », « mm:ss », « hh:mm:ss.mmm » ou un nombre de secondes.</summary>
    public static bool TryParseTimecode(string text, double fps, out double seconds)
    {
        seconds = 0;
        text = text.Trim().Replace(',', '.');
        if (text.Length == 0) return false;
        if (!text.Contains(':')) return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) && seconds >= 0;
        var parts = text.Split(':');
        if (parts.Length > 4) return false;
        var nums = new double[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out nums[i]) || nums[i] < 0) return false;
        double h = 0, m = 0, sec = 0, f = 0;
        if (parts.Length == 4) { h = nums[0]; m = nums[1]; sec = nums[2]; f = nums[3]; }
        else if (parts.Length == 3) { h = nums[0]; m = nums[1]; sec = nums[2]; }
        else { m = nums[0]; sec = nums[1]; }
        seconds = h * 3600 + m * 60 + sec + (parts.Length == 4 ? f / (fps > 0 ? fps : 25) : 0);
        return true;
    }

    public static string Timecode(double seconds, double fps = 25)
    {
        if (seconds < 0) seconds = 0;
        var total = (long)Math.Floor(seconds);
        var h = total / 3600;
        var m = total % 3600 / 60;
        var s = total % 60;
        var f = (int)Math.Floor((seconds - total) * (fps > 0 ? fps : 25));
        return $"{h:00}:{m:00}:{s:00}:{f:00}";
    }
}
