using System.Diagnostics;
using PlatFormAV.Core.Editing;
using PlatFormAV.Core.Hardware;
using PlatFormAV.Core.Media;
using PlatFormAV.Core.Models;
using PlatFormAV.Core.Settings;

namespace PlatFormAV.App;

/// <summary>État partagé de l'application (réglages, outils FFmpeg, matériel, projet courant).</summary>
public static class AppState
{
    public static bool FirstRun { get; } = !File.Exists(SettingsStore.FilePath);
    public static AppSettings Settings { get; set; } = SettingsStore.Load();
    public static FfTools? Tools { get; set; }
    public static HardwareProfile? Hardware { get; set; }
    public static Project Project { get; set; } = new();
    public static UndoStack Undo { get; } = new();

    public static void ReloadTools() => Tools = FfTools.Locate(string.IsNullOrWhiteSpace(Settings.FfmpegDir) ? null : Settings.FfmpegDir);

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
                var idx = await KeyframeIndex.LoadAsync(Tools!, s.Path, stream, s.StartTime);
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
        var idx = await KeyframeIndex.LoadAsync(Tools, s.Path, stream, s.StartTime);
        lock (Keyframes) Keyframes[k] = idx;
        return idx;
    }

    public static void Save() { try { SettingsStore.Save(Settings); } catch { } }
}

public static class FrameGrabber
{
    /// <summary>Extrait une image JPEG de la source à l'instant donné (aperçu de la tête de lecture).</summary>
    public static async Task<byte[]?> GrabAsync(FfTools ff, string path, double time, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ff.FfmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[]
        {
            "-v", "error", "-ss", Fmt.Sec(Math.Max(0, time)), "-i", path, "-frames:v", "1",
            "-vf", "scale=-2:540,format=yuvj420p", "-f", "image2pipe", "-c:v", "mjpeg", "-q:v", "3", "-",
        }) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi)!;
        using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });
        var err = p.StandardError.ReadToEndAsync();
        using var ms = new MemoryStream();
        await p.StandardOutput.BaseStream.CopyToAsync(ms, ct).ConfigureAwait(false);
        await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        await err.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return ms.Length > 0 ? ms.ToArray() : null;
    }
}
