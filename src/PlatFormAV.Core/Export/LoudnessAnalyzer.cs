using System.Globalization;
using System.Text.RegularExpressions;
using PlatFormAV.Core.Media;
using PlatFormAV.Core.Models;

namespace PlatFormAV.Core.Export;

/// <summary>Mesure du volume intégré (EBU R128 / ITU-R BS.1770, en LUFS) d'un passage audio de la timeline.</summary>
public static class LoudnessAnalyzer
{
    private static readonly Regex Integrated = new(@"I:\s+(-?\d+(?:\.\d+)?|-inf)\s+LUFS", RegexOptions.Compiled);

    /// <summary>Retourne null si le passage est silencieux ou illisible.</summary>
    public static async Task<double?> MeasureAsync(FfTools ff, MediaSource src, Clip clip, CancellationToken ct = default)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostats", "-v", "info",
            "-ss", Fmt.Sec(clip.SourceIn), "-t", Fmt.Sec(clip.SourceLength), "-i", src.Path,
            "-map", $"0:{clip.StreamIndex}", "-vn", "-af", "ebur128=framelog=quiet", "-f", "null", "-",
        };
        var r = await ProcessRunner.RunAsync(ff.FfmpegPath, args, ct);
        if (r.ExitCode != 0) return null;
        var m = Integrated.Matches(r.StdErr);
        if (m.Count == 0) return null;
        var txt = m[^1].Groups[1].Value;
        if (txt == "-inf") return null;
        var v = double.Parse(txt, CultureInfo.InvariantCulture);
        return v < -60 ? null : v;
    }
}
