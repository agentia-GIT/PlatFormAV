using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PlatFormAV.Core.Media;
using PlatFormAV.Core.Models;
using PlatFormAV.Core.Settings;

namespace PlatFormAV.Core.Export;

public sealed record Cue(double Start, double End, string Text);

public sealed class SubPlan
{
    public List<string> InputArgs { get; } = new();
    public List<string> MapArgs { get; } = new();
    public List<string> CodecArgs { get; } = new();
    public List<string> MetaArgs { get; } = new();
    public int Count { get; set; }
}

/// <summary>
/// Pistes de sous-titres : extraction en SRT, découpe / décalage / vitesse selon les clips, fusion en un seul fichier par piste.
/// Les sous-titres image (PGS, VobSub) ne peuvent qu'être copiés tels quels, sur une piste à un seul clip, en MKV.
/// </summary>
public static class SubtitleExport
{
    private static readonly Regex TimeLine = new(@"(\d+):(\d\d):(\d\d)[,.](\d{1,3})\s*-->\s*(\d+):(\d\d):(\d\d)[,.](\d{1,3})", RegexOptions.Compiled);

    private static double T(string h, string m, string s, string ms) =>
        int.Parse(h, CultureInfo.InvariantCulture) * 3600 + int.Parse(m, CultureInfo.InvariantCulture) * 60
        + int.Parse(s, CultureInfo.InvariantCulture) + int.Parse(ms.PadRight(3, '0'), CultureInfo.InvariantCulture) / 1000.0;

    public static List<Cue> ParseSrt(string text)
    {
        var cues = new List<Cue>();
        var lines = text.Replace("\r", "").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var m = TimeLine.Match(lines[i]);
            if (!m.Success) continue;
            var sb = new StringBuilder();
            var j = i + 1;
            while (j < lines.Length && lines[j].Trim().Length > 0)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(lines[j]);
                j++;
            }
            cues.Add(new Cue(T(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value),
                             T(m.Groups[5].Value, m.Groups[6].Value, m.Groups[7].Value, m.Groups[8].Value), sb.ToString()));
            i = j;
        }
        return cues;
    }

    private static string Ts(double t)
    {
        var ms = (long)Math.Round(Math.Max(0, t) * 1000);
        return $"{ms / 3600000:00}:{ms / 60000 % 60:00}:{ms / 1000 % 60:00},{ms % 1000:000}";
    }

    public static string FormatSrt(IEnumerable<Cue> cues)
    {
        var sb = new StringBuilder();
        var n = 1;
        foreach (var c in cues.OrderBy(c => c.Start))
            sb.Append(n++).Append('\n').Append(Ts(c.Start)).Append(" --> ").Append(Ts(c.End)).Append('\n').Append(c.Text).Append("\n\n");
        return sb.ToString();
    }

    /// <summary>Phrases visibles à l'instant donné de la source (aperçu).</summary>
    public static string TextAt(IReadOnlyList<Cue> cues, double t) =>
        string.Join("\n", cues.Where(c => t >= c.Start && t < c.End).Select(c => c.Text));

    /// <summary>Conserve les phrases qui recoupent la partie utilisée du clip, remises sur la timeline (décalage et vitesse).</summary>
    public static IEnumerable<Cue> ClipCues(IEnumerable<Cue> source, Clip c)
    {
        var lo = c.SourceIn;
        var hi = c.SourceOut;
        foreach (var q in source)
        {
            var s = Math.Max(q.Start, lo);
            var e = Math.Min(q.End, hi);
            if (e - s < 0.01) continue;
            yield return new Cue(c.TimelineStart + (s - lo) / c.Speed, c.TimelineStart + (e - lo) / c.Speed, q.Text);
        }
    }

    public static SubPlan Plan(Project project, List<Track> tracks, ExportOptions o, ExportPlan plan, int firstInput)
    {
        var sp = new SubPlan();
        var inputIdx = firstInput;
        var mp4 = o.Container == ContainerFormat.Mp4;
        var trackNo = 0;
        foreach (var t in tracks.Where(t => t.Kind == TrackKind.Subtitle))
        {
            var clips = t.Clips.OrderBy(c => c.TimelineStart).ToList();
            var infos = clips.Select(c => (Clip: c, Src: project.Source(c.SourceId), Stream: project.Source(c.SourceId)?.Stream(c.StreamIndex)))
                .Where(x => x.Src != null && x.Stream != null).ToList();
            if (infos.Count == 0) continue;
            var tag = $"sub{trackNo}_{t.Id[..Math.Min(4, t.Id.Length)]}";
            var lang = t.Language.Length == 3 ? t.Language : infos[0].Stream!.Language;

            if (infos.Any(x => x.Stream!.IsBitmapSubtitle))
            {
                if (mp4) { plan.Warnings.Add($"Piste {t.Name} : les sous-titres image (PGS, VobSub) ne sont pas pris en charge en MP4 : piste ignorée. Choisissez MKV."); continue; }
                if (infos.Count != 1 || infos.Any(x => !x.Stream!.IsBitmapSubtitle))
                { plan.Warnings.Add($"Piste {t.Name} : les sous-titres image ne peuvent être exportés que sur une piste à un seul clip : piste ignorée."); continue; }
                var (c, src, st) = infos[0];
                var tmp = Path.Combine(plan.TempDir!, tag + ".mkv");
                var step = new PlanStep { Title = $"Extraction sous-titres {t.Name} (copie)", Duration = 0.001 };
                step.Args.AddRange(new[] { "-y", "-hide_banner", "-nostats", "-progress", "pipe:1" });
                step.Args.AddRange(new[] { "-ss", Fmt.Sec(c.SourceIn), "-t", Fmt.Sec(c.SourceLength), "-i", src!.Path, "-map", $"0:{c.StreamIndex}", "-c:s", "copy", tmp });
                plan.Steps.Add(step);
                if (c.TimelineStart > 1e-4) sp.InputArgs.AddRange(new[] { "-itsoffset", Fmt.Sec(c.TimelineStart) });
                sp.InputArgs.AddRange(new[] { "-i", tmp });
                sp.MapArgs.AddRange(new[] { "-map", $"{inputIdx}:0" });
                sp.CodecArgs.AddRange(new[] { $"-c:s:{trackNo}", "copy" });
                plan.Notes.Add($"Piste {t.Name} : sous-titres image copiés tels quels (pas de changement de vitesse).");
            }
            else
            {
                // Texte : une extraction SRT par flux source distinct, puis une fusion en un fichier pour la piste.
                var extracted = new Dictionary<(string, int), string>();
                var k = 0;
                foreach (var (c, src, st) in infos)
                {
                    var key = (src!.Id, c.StreamIndex);
                    if (extracted.ContainsKey(key)) continue;
                    var f = Path.Combine(plan.TempDir!, $"{tag}_src{k++}.srt");
                    extracted[key] = f;
                    var step = new PlanStep { Title = $"Extraction sous-titres {t.Name} ({src.FileName})", Duration = 0.001 };
                    step.Args.AddRange(new[] { "-y", "-hide_banner", "-nostats", "-progress", "pipe:1" });
                    step.Args.AddRange(new[] { "-i", src.Path, "-map", $"0:{c.StreamIndex}", "-c:s", "srt", f });
                    plan.Steps.Add(step);
                }
                var merged = Path.Combine(plan.TempDir!, tag + ".srt");
                var jobs = infos.Select(x => (x.Clip, File: extracted[(x.Src!.Id, x.Clip.StreamIndex)])).ToList();
                plan.Steps.Add(new PlanStep
                {
                    Title = $"Fusion des sous-titres {t.Name}",
                    Duration = 0.001,
                    Custom = async ct =>
                    {
                        var all = new List<Cue>();
                        var cache = new Dictionary<string, List<Cue>>();
                        foreach (var (clip, file) in jobs)
                        {
                            if (!cache.TryGetValue(file, out var cues))
                                cache[file] = cues = ParseSrt(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false));
                            all.AddRange(ClipCues(cues, clip));
                        }
                        await File.WriteAllTextAsync(merged, FormatSrt(all), new UTF8Encoding(false), ct).ConfigureAwait(false);
                    },
                });
                if (infos.Any(x => x.Stream!.Codec is "ass" or "ssa"))
                    plan.Notes.Add($"Piste {t.Name} : sous-titres ASS convertis en texte simple (styles et positions perdus).");
                sp.InputArgs.AddRange(new[] { "-i", merged });
                sp.MapArgs.AddRange(new[] { "-map", $"{inputIdx}:0" });
                sp.CodecArgs.AddRange(new[] { $"-c:s:{trackNo}", mp4 ? "mov_text" : "srt" });
            }
            sp.MetaArgs.AddRange(new[] { $"-metadata:s:s:{trackNo}", $"title={t.Name}" });
            if (lang.Length == 3) sp.MetaArgs.AddRange(new[] { $"-metadata:s:s:{trackNo}", $"language={lang}" });
            inputIdx++;
            trackNo++;
        }
        sp.Count = trackNo;
        return sp;
    }
}
