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
            var first = p.StandardOutput.ReadLine() ?? "";
            p.WaitForExit(5000);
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
