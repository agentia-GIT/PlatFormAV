using System.Diagnostics;
using System.Globalization;
using PlatFormAV.Core.Media;

namespace PlatFormAV.Core.Export;

public sealed class ExportProgress
{
    public int StepIndex { get; init; }
    public int StepCount { get; init; }
    public string StepTitle { get; init; } = "";
    /// <summary>Avancement global 0..1.</summary>
    public double Fraction { get; init; }
    public string Speed { get; init; } = "";
    public TimeSpan? Eta { get; init; }
}

public sealed class ExportException : Exception
{
    public string FfmpegLog { get; }
    public ExportException(string message, string log) : base(message) { FfmpegLog = log; }
}

public static class ExportRunner
{
    public static async Task RunAsync(
        ExportPlan plan,
        FfTools ff,
        string processPriority,
        IProgress<ExportProgress>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        var priority = processPriority switch
        {
            "BelowNormal" => ProcessPriorityClass.BelowNormal,
            "High" => ProcessPriorityClass.High,
            _ => ProcessPriorityClass.Normal,
        };

        var totalWork = plan.Steps.Sum(s => Math.Max(0.001, s.Duration));
        double doneWork = 0;
        var clock = Stopwatch.StartNew();
        var outputExisted = File.Exists(plan.OutputPath);

        try
        {
            if (plan.TempDir != null) Directory.CreateDirectory(plan.TempDir);
            var outDir = Path.GetDirectoryName(Path.GetFullPath(plan.OutputPath));
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

            for (int i = 0; i < plan.Steps.Count; i++)
            {
                var step = plan.Steps[i];
                ct.ThrowIfCancellationRequested();
                foreach (var (path, content) in step.FilesToWrite)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await File.WriteAllTextAsync(path, content, ct).ConfigureAwait(false);
                }

                log?.Invoke($"── {step.Title} ({i + 1}/{plan.Steps.Count})");
                if (step.Custom != null)
                {
                    await step.Custom(ct).ConfigureAwait(false);
                    doneWork += Math.Max(0.001, step.Duration);
                    continue;
                }
                log?.Invoke(step.ToCommandLine(ff.FfmpegPath));

                var stepWork = Math.Max(0.001, step.Duration);
                var speed = "";
                var stderrTail = new Queue<string>();
                var stepIndex = i;
                var baseDone = doneWork;

                void OnOut(string line)
                {
                    var eq = line.IndexOf('=');
                    if (eq <= 0) return;
                    var key = line[..eq];
                    var val = line[(eq + 1)..].Trim();
                    if (key == "speed") speed = val;
                    if (key is "out_time_us" or "out_time_ms")
                    {
                        if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0)
                        {
                            var sec = us / 1_000_000.0;
                            var inStep = Math.Min(stepWork, sec);
                            var frac = (baseDone + inStep) / totalWork;
                            TimeSpan? eta = null;
                            var el = clock.Elapsed.TotalSeconds;
                            if (frac > 0.01 && el > 2) eta = TimeSpan.FromSeconds(el / frac * (1 - frac));
                            progress?.Report(new ExportProgress
                            {
                                StepIndex = stepIndex + 1, StepCount = plan.Steps.Count, StepTitle = step.Title,
                                Fraction = Math.Clamp(frac, 0, 1), Speed = speed, Eta = eta,
                            });
                        }
                    }
                }

                void OnErr(string line)
                {
                    lock (stderrTail)
                    {
                        stderrTail.Enqueue(line);
                        while (stderrTail.Count > 60) stderrTail.Dequeue();
                    }
                    log?.Invoke(line);
                }

                var r = await ProcessRunner.RunAsync(ff.FfmpegPath, step.Args, ct, OnOut, OnErr, priority, step.WorkDir).ConfigureAwait(false);
                if (r.ExitCode != 0)
                {
                    string tail;
                    lock (stderrTail) tail = string.Join(Environment.NewLine, stderrTail);
                    throw new ExportException($"FFmpeg a échoué à l'étape « {step.Title} » (code {r.ExitCode}).", tail);
                }
                doneWork += stepWork;
            }
            progress?.Report(new ExportProgress { StepIndex = plan.Steps.Count, StepCount = plan.Steps.Count, StepTitle = "Terminé", Fraction = 1 });
        }
        catch (OperationCanceledException)
        {
            // Annulation : on retire la sortie partielle que nous avons créée.
            if (!outputExisted) TryDelete(plan.OutputPath);
            throw;
        }
        catch (ExportException)
        {
            if (!outputExisted) TryDelete(plan.OutputPath);
            throw;
        }
        finally
        {
            if (plan.TempDir != null)
            {
                try { if (Directory.Exists(plan.TempDir)) Directory.Delete(plan.TempDir, true); } catch { }
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
