using System.Globalization;
using System.Text;
using PlatFormAV.Core.Hardware;
using PlatFormAV.Core.Media;
using PlatFormAV.Core.Models;
using PlatFormAV.Core.Settings;

namespace PlatFormAV.Core.Export;

public enum ExportMode { Lossless, EncodeX265 }

public sealed class ExportOptions
{
    public string OutputPath { get; set; } = "";
    public ExportMode Mode { get; set; } = ExportMode.Lossless;
    public ContainerFormat Container { get; set; } = ContainerFormat.Mkv;
    public VideoEncoder Encoder { get; set; } = VideoEncoder.X265Cpu;
    public RateMode RateMode { get; set; } = RateMode.MatchSource;
    public double BitrateFactor { get; set; } = 1.10;
    public int Crf { get; set; } = 14;
    /// <summary>Dimensions de sortie imposées (0 = la plus grande vidéo de la timeline). Homothétie conservée, bandes noires si besoin.</summary>
    public int OutWidth { get; set; }
    public int OutHeight { get; set; }
    public string X265Preset { get; set; } = "slow";
    public bool TenBit { get; set; } = true;
    public bool TwoPass { get; set; } = true;
    public bool AudioCopyWhenPossible { get; set; } = true;
    public string AudioCodec { get; set; } = "auto";
    /// <summary>Disposition audio de sortie : auto (plus grand nombre de canaux de la piste), mono, stereo, 5.1, 7.1.</summary>
    public string AudioChannels { get; set; } = "auto";
    /// <summary>Fréquence d'échantillonnage de sortie (0 = la plus élevée de la piste).</summary>
    public int AudioSampleRate { get; set; }
    /// <summary>Upmix : renforce le canal central (voix, dialogues).</summary>
    public bool DialogBoost { get; set; } = true;
    /// <summary>Égalise le volume perçu (LUFS) entre les passages audio de la timeline.</summary>
    public bool EqualizeLoudness { get; set; }
    /// <summary>Niveau visé en LUFS (négatif) ; 0 = moyenne des passages mesurés.</summary>
    public double LoudnessTarget { get; set; }
    /// <summary>Volume intégré mesuré (LUFS) par id de clip audio ; rempli par l'application avant la planification.</summary>
    public Dictionary<string, double> ClipLoudness { get; set; } = new();
    public int Threads { get; set; }
    public string HwDecode { get; set; } = "auto";
    public int HwDecodeMaxInputs { get; set; } = 6;
    public int RcLookahead { get; set; }
    public int ThreadQueueSize { get; set; } = 512;
    public int MaxMuxingQueue { get; set; } = 1024;
    public string TempDir { get; set; } = "";

    public static ExportOptions From(AppSettings s) => new()
    {
        Container = s.Container,
        Encoder = s.Encoder,
        RateMode = s.RateMode,
        BitrateFactor = s.BitrateFactor,
        Crf = s.Crf,
        X265Preset = s.X265Preset,
        TenBit = s.TenBit,
        TwoPass = s.TwoPass,
        AudioCopyWhenPossible = s.AudioCopyWhenPossible,
        AudioCodec = s.AudioCodec,
        Threads = s.Threads,
        HwDecode = s.HwDecode,
        HwDecodeMaxInputs = s.HwDecodeMaxInputs,
        RcLookahead = s.RcLookahead,
        ThreadQueueSize = s.ThreadQueueSize,
        MaxMuxingQueue = s.MaxMuxingQueue,
        TempDir = s.TempDir,
    };
}

public sealed class PlanStep
{
    public string Title { get; set; } = "";
    public List<string> Args { get; } = new();
    /// <summary>Durée de sortie attendue (s), pour la barre de progression.</summary>
    public double Duration { get; set; }
    public Dictionary<string, string> FilesToWrite { get; } = new();
    /// <summary>Étape exécutée par l'application (sans FFmpeg), p. ex. la fusion des sous-titres.</summary>
    public Func<CancellationToken, Task>? Custom { get; set; }
    public string? WorkDir { get; set; }

    public string ToCommandLine(string ffmpeg)
    {
        static string Q(string a) => a.Length == 0 || a.Any(c => char.IsWhiteSpace(c) || "[]();&|'".Contains(c))
            ? "\"" + a.Replace("\"", "\\\"") + "\"" : a;
        return Q(ffmpeg) + " " + string.Join(' ', Args.Select(Q));
    }
}

public sealed class ExportPlan
{
    public List<PlanStep> Steps { get; } = new();
    public List<string> Warnings { get; } = new();
    /// <summary>Informations (réduction, bandes noires, débit relevé) : ni erreur ni risque.</summary>
    public List<string> Notes { get; } = new();
    public string OutputPath { get; set; } = "";
    public string? TempDir { get; set; }
    public double TotalDuration { get; set; }
    public string Summary { get; set; } = "";
}

public delegate KeyframeIndex? KeyframeLookup(MediaSource source, int streamIndex);

public static class ExportPlanner
{
    private const double Eps = 1e-4;

    private sealed record Seg(Clip Clip, MediaSource Src, double In, double Out, bool Aligned, double? InDts, double? OutDts)
    {
        public double Dur => Out - In;
    }

    /// <summary>Marge de recherche grossière avant la coupe : la recherche -ss d'ffmpeg en copie peut atterrir
    /// bien avant la cible (index MKV clairsemé), on laisse donc la coupe précise au filtre de sortie.</summary>
    private const double CoarseMargin = 10;

    private static bool NeedsCut(Seg s) => s.In > 0.1 || s.Out < s.Src.Duration - 0.05;

    /// <summary>
    /// Étape d'extraction en copie de flux, précise à l'image clé près.
    /// ffmpeg filtre le début et la fin d'une copie sur le dts des paquets : on cale donc -ss (sortie) et -t
    /// sur les dts des images clés, après une recherche grossière en entrée (l'index MKV peut être clairsemé).
    /// </summary>
    private static PlanStep StageStep(Seg s, string title, string tmpFile)
    {
        var guard = s.Aligned ? 0.002 : 0;
        var coarse = Math.Max(0, s.In - CoarseMargin);
        var startKey = s.InDts ?? s.In;
        var endKey = s.InDts.HasValue && !s.OutDts.HasValue ? s.Out + 5 : s.OutDts ?? s.Out;
        var outSs = startKey - coarse - guard;
        // Début de fichier : le dts de la première image clé est souvent négatif, un filtre -ss la supprimerait.
        var baseSs = outSs > 0.001 && !(coarse == 0 && s.In <= 0.25) ? outSs : 0;
        var limit = endKey - coarse - (s.OutDts.HasValue || (s.Aligned && !s.InDts.HasValue) ? guard : 0);
        var t = Math.Max(0.01, limit - baseSs);

        var step = new PlanStep { Title = title, Duration = s.Dur };
        step.Args.AddRange(Head());
        if (coarse > 0) step.Args.AddRange(new[] { "-ss", Fmt.Sec(coarse) });
        step.Args.AddRange(new[] { "-i", s.Src.Path });
        if (baseSs > 0) step.Args.AddRange(new[] { "-ss", Fmt.Sec(baseSs) });
        step.Args.AddRange(new[]
        {
            "-t", Fmt.Sec(t), "-map", $"0:{s.Clip.StreamIndex}", "-c", "copy",
            "-avoid_negative_ts", "make_zero", "-f", "matroska", tmpFile,
        });
        return step;
    }

    public static ExportPlan Build(Project project, ExportOptions o, KeyframeLookup keyframes, HardwareProfile? hw, FfTools? ff)
    {
        if (string.IsNullOrWhiteSpace(o.OutputPath)) throw new InvalidOperationException("Aucun fichier de sortie n'est défini.");
        var tracks = project.Tracks.Where(t => !t.Muted && t.Clips.Count > 0).ToList();
        if (tracks.Count == 0) throw new InvalidOperationException("La timeline est vide (ou toutes les pistes sont muettes).");
        foreach (var c in tracks.SelectMany(t => t.Clips))
            if (project.Source(c.SourceId) == null)
                throw new InvalidOperationException($"Source introuvable pour le clip « {c.Name} ».");

        var plan = new ExportPlan { OutputPath = o.OutputPath };
        var baseTmp = string.IsNullOrWhiteSpace(o.TempDir) ? Path.GetTempPath() : o.TempDir;
        plan.TempDir = Path.Combine(baseTmp, "pfav_" + Guid.NewGuid().ToString("N")[..8]);

        if (o.Mode == ExportMode.Lossless) BuildLossless(project, tracks, o, keyframes, plan);
        else BuildEncode(project, tracks, o, hw, ff, plan);
        return plan;
    }

    // ───────────────────────── Sans recompression ─────────────────────────

    private static void BuildLossless(Project project, List<Track> tracks, ExportOptions o, KeyframeLookup keyframes, ExportPlan plan)
    {
        if (tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Clips).Any(c => c.HasTransform))
            plan.Warnings.Add("Position et taille des clips vidéo ignorées : elles ne s'appliquent qu'avec recompression (export x265).");
        foreach (var c in tracks.SelectMany(t => t.Clips).Where(c => c.HasSpeed))
            plan.Warnings.Add($"Vitesse de « {c.Name} » (×{c.Speed:0.##}) ignorée : le ralenti et l'accélération exigent la recompression (export x265).");
        // 1. Alignement des coupes sur les images clés (vidéo) ; l'audio lié suit exactement la vidéo.
        var snapped = new Dictionary<string, (double In, double Out, double? InDts, double? OutDts)>();
        foreach (var t in tracks.Where(t => t.Kind == TrackKind.Video))
            foreach (var c in t.Clips)
            {
                var src = project.Source(c.SourceId)!;
                var (i, e, inDts, outDts, note) = SnapToKeyframes(c, src, keyframes(src, c.StreamIndex));
                snapped[c.Id] = (i, e, inDts, outDts);
                if (note != null) plan.Warnings.Add(note);
            }
        (double In, double Out, double? InDts, double? OutDts, bool Aligned) Resolve(Clip c)
        {
            if (snapped.TryGetValue(c.Id, out var s)) return (s.In, s.Out, s.InDts, s.OutDts, true);
            foreach (var t in tracks.Where(t => t.Kind == TrackKind.Video))
                foreach (var v in t.Clips)
                    if (v.SourceId == c.SourceId
                        && Math.Abs(v.SourceIn - c.SourceIn) < 1e-6 && Math.Abs(v.Length - c.Length) < 1e-6
                        && snapped.TryGetValue(v.Id, out var vs))
                        return (vs.In, vs.Out, null, null, true);
            return (c.SourceIn, c.SourceOut, null, null, false);
        }

        var inputs = new List<string>();
        var maps = new List<string>();
        var meta = new List<string>();
        var inputCount = 0;
        double totalDur = 0;
        int vOut = 0, aOut = 0;

        for (int ti = 0; ti < tracks.Count; ti++)
        {
            var t = tracks[ti];
            if (t.Kind == TrackKind.Subtitle) continue;
            var segs = t.Clips.OrderBy(c => c.TimelineStart).Select(c =>
            {
                var src = project.Source(c.SourceId)!;
                var (i, e, id, od, al) = Resolve(c);
                return new Seg(c, src, i, e, al, id, od);
            }).Where(s => s.Dur > 0.001).ToList();
            if (segs.Count == 0) continue;

            var lead = t.Clips.Min(c => c.TimelineStart);
            double gaps = 0;
            var ordered = t.Clips.OrderBy(c => c.TimelineStart).ToList();
            for (int k = 1; k < ordered.Count; k++) gaps += Math.Max(0, ordered[k].TimelineStart - ordered[k - 1].End);
            if (gaps > 0.02)
                plan.Warnings.Add($"Piste {t.Name} : {gaps:0.##} s de vide supprimé(s) (sans recompression, les pistes ne peuvent pas contenir de trous). Les éléments suivants sont décalés par rapport aux autres pistes.");

            CheckHomogeneous(t, segs, plan);
            CheckContainer(t, segs, o, plan);

            var leadArgs = lead > Eps ? new[] { "-itsoffset", Fmt.Sec(lead) } : Array.Empty<string>();
            var first = segs[0];
            int inputIdx;
            string mapSpec;

            if (segs.Count == 1 && !NeedsCut(first))
            {
                inputs.AddRange(leadArgs);
                inputs.AddRange(new[] { "-i", first.Src.Path });
                inputIdx = inputCount++;
                mapSpec = $"{inputIdx}:{first.Clip.StreamIndex}";
            }
            else
            {
                var list = new StringBuilder();
                var staged = new List<string>();
                for (int k = 0; k < segs.Count; k++)
                {
                    var tmpFile = Path.Combine(plan.TempDir!, $"t{ti}_s{k}.mkv");
                    plan.Steps.Add(StageStep(segs[k], $"Extraction {t.Name} – segment {k + 1}/{segs.Count}", tmpFile));
                    staged.Add(tmpFile);
                    list.Append("file '").Append(tmpFile.Replace('\\', '/').Replace("'", "'\\''")).Append("'\n");
                }
                inputs.AddRange(leadArgs);
                if (staged.Count == 1)
                {
                    inputs.AddRange(new[] { "-i", staged[0] });
                    mapSpec = $"{inputCount}:0";
                }
                else
                {
                    var listPath = Path.Combine(plan.TempDir!, $"t{ti}.txt");
                    plan.Steps[0].FilesToWrite[listPath] = list.ToString();
                    inputs.AddRange(new[] { "-f", "concat", "-safe", "0", "-i", listPath });
                    mapSpec = $"{inputCount}:0";
                }
                inputIdx = inputCount++;
            }

            maps.AddRange(new[] { "-map", mapSpec });
            if (t.Kind == TrackKind.Video)
            {
                meta.AddRange(new[] { $"-metadata:s:v:{vOut}", $"title={t.Name}" });
                vOut++;
            }
            else
            {
                meta.AddRange(new[] { $"-metadata:s:a:{aOut}", $"title={t.Name}" });
                var lang = t.Language.Length == 3 ? t.Language : first.Src.Stream(first.Clip.StreamIndex)?.Language ?? "";
                if (lang.Length == 3) meta.AddRange(new[] { $"-metadata:s:a:{aOut}", $"language={lang}" });
                aOut++;
            }
            totalDur = Math.Max(totalDur, lead + segs.Sum(s => s.Dur));
        }

        var sub = SubtitleExport.Plan(project, tracks, o, plan, inputCount);
        inputs.AddRange(sub.InputArgs);
        maps.AddRange(sub.MapArgs);
        meta.AddRange(sub.CodecArgs);
        meta.AddRange(sub.MetaArgs);
        var final = new PlanStep { Title = "Assemblage (copie des flux, sans recompression)", Duration = totalDur };
        final.Args.AddRange(Head());
        final.Args.AddRange(inputs);
        final.Args.AddRange(maps);
        final.Args.AddRange(new[] { "-map_metadata", "-1", "-map_chapters", "-1", "-c", "copy" });
        final.Args.AddRange(meta);
        if (o.Container == ContainerFormat.Mp4) final.Args.AddRange(new[] { "-movflags", "+faststart" });
        final.Args.Add(o.OutputPath);
        plan.Steps.Add(final);
        plan.TotalDuration = totalDur;
        plan.Summary = $"Sans recompression · {vOut} piste(s) vidéo, {aOut} piste(s) audio" + (sub.Count > 0 ? $", {sub.Count} sous-titre(s)" : "") + $" · {Fmt.Timecode(totalDur)}";
    }

    /// <summary>
    /// Règle unique pour toutes les coupes : chaque borne recule sur l'image clé précédente.
    /// Deux clips contigus dans la source restent donc contigus (aucune image dupliquée ou perdue).
    /// </summary>
    private static (double In, double Out, double? InDts, double? OutDts, string? Note) SnapToKeyframes(Clip c, MediaSource src, KeyframeIndex? ki)
    {
        if (ki == null || ki.Times.Length == 0)
            return (c.SourceIn, c.SourceOut, null, null, $"Images clés introuvables pour « {src.FileName} » : coupes non alignées (le début peut présenter des artefacts).");

        var i = ki.PrevAtOrBefore(c.SourceIn);
        var atEnd = c.SourceOut >= src.Duration - 0.01;
        var e = atEnd ? c.SourceOut : ki.PrevAtOrBefore(c.SourceOut);
        string? note = null;
        if (!atEnd && e <= i + 0.01)
        {
            var n = ki.NextAfter(i);
            if (n.HasValue) { e = n.Value; atEnd = false; }
            else { e = c.SourceOut; atEnd = true; }
            note = $"Clip « {c.Name} » plus court qu'un GOP : il est étendu jusqu'à l'image clé suivante ({Fmt.Timecode(e)}).";
        }
        else if (Math.Abs(i - c.SourceIn) > 0.02 || (!atEnd && Math.Abs(e - c.SourceOut) > 0.02))
            note = $"Coupe de « {c.Name} » alignée sur les images clés : {Fmt.Timecode(c.SourceIn)}→{Fmt.Timecode(c.SourceOut)} devient {Fmt.Timecode(i)}→{Fmt.Timecode(e)}.";
        return (i, e, ki.DtsOf(i), atEnd ? null : ki.DtsOf(e), note);
    }

    private static string Signature(StreamInfo? st) =>
        st == null ? "?" : st.Kind == TrackKind.Subtitle ? st.Codec.ToUpperInvariant() : st.Kind == TrackKind.Video
            ? $"{st.Codec.ToUpperInvariant()} {st.Width}x{st.Height} {st.PixFmt} {st.Fps.ToString("0.###", CultureInfo.InvariantCulture)} fps"
            : $"{st.Codec.ToUpperInvariant()} {st.SampleRate} Hz {st.Channels} ch";

    private static void CheckHomogeneous(Track t, List<Seg> segs, ExportPlan plan)
    {
        var sig = segs.Select(s => Signature(s.Src.Stream(s.Clip.StreamIndex))).Distinct().ToList();
        if (sig.Count > 1)
            plan.Warnings.Add($"Piste {t.Name} : les segments n'ont pas tous les mêmes paramètres ({string.Join(" ; ", sig)}). L'assemblage sans recompression risque d'être illisible : préférez l'export x265.");
    }

    /// <summary>
    /// Pistes dont les clips n'ont pas le même format (codec, taille, format de pixel, cadence / fréquence, canaux).
    /// Une copie de flux ne peut pas les enchaîner proprement : la recompression est alors nécessaire.
    /// </summary>
    public static List<string> FormatMismatches(Project project)
    {
        var res = new List<string>();
        foreach (var t in project.Tracks.Where(t => t.Kind != TrackKind.Subtitle))
        {
            var sig = t.Clips.Select(c => Signature(project.Source(c.SourceId)?.Stream(c.StreamIndex))).Distinct().ToList();
            if (sig.Count > 1) res.Add($"{t.Name} : formats différents — {string.Join("  ≠  ", sig)}");
        }
        foreach (var c in project.AllClips.Where(c => c.HasSpeed).GroupBy(c => c.Name))
            res.Add($"Vitesse modifiée : « {c.Key} » ×{c.First().Speed:0.##}");
        return res;
    }

    // Lanczos + arrondi précis + chroma pleine résolution : meilleur compromis netteté / anneaux pour l'agrandissement comme pour la réduction.
    private const string ScaleFlags = "lanczos+accurate_rnd+full_chroma_int";

    private static readonly string[] Mp4Unfriendly = { "truehd", "dts", "vorbis", "hdmv_pgs_subtitle" };

    private static void CheckContainer(Track t, List<Seg> segs, ExportOptions o, ExportPlan plan)
    {
        if (o.Container != ContainerFormat.Mp4) return;
        foreach (var s in segs.Select(s => s.Src.Stream(s.Clip.StreamIndex)).Where(s => s != null).Distinct())
            if (Mp4Unfriendly.Contains(s!.Codec) || s.Codec.StartsWith("pcm_"))
            {
                plan.Warnings.Add($"Piste {t.Name} : le codec {s.Codec.ToUpperInvariant()} n'est pas fiable dans un MP4. Choisissez MKV.");
                break;
            }
    }

    // ───────────────────────── Encodage x265 ─────────────────────────

    private static void BuildEncode(Project project, List<Track> tracks, ExportOptions o, HardwareProfile? hw, FfTools? ff, ExportPlan plan)
    {
        var vTracks = tracks.Where(t => t.Kind == TrackKind.Video).ToList();
        var aTracks = tracks.Where(t => t.Kind == TrackKind.Audio).ToList();
        var vClips = vTracks.SelectMany(t => t.Clips).ToList();
        var total = tracks.Where(t => t.Kind != TrackKind.Subtitle).SelectMany(t => t.Clips).Select(c => c.End).DefaultIfEmpty(0).Max();
        if (total <= 0) total = tracks.SelectMany(t => t.Clips).Max(c => c.End);
        plan.TotalDuration = total;

        var inputArgs = new List<string>();
        var inputCount = 0;
        var useHw = !string.Equals(o.HwDecode, "none", StringComparison.OrdinalIgnoreCase) && o.HwDecode.Length > 0;
        if (useHw && vClips.Count > o.HwDecodeMaxInputs)
        {
            useHw = false;
            plan.Warnings.Add($"Décodage matériel désactivé : {vClips.Count} clips vidéo ouvriraient autant de sessions de décodage (limite réglée à {o.HwDecodeMaxInputs}).");
        }

        int AddClipInput(Clip c, MediaSource src, bool video, double? itsOffset = null)
        {
            if (video && useHw) inputArgs.AddRange(new[] { "-hwaccel", o.HwDecode });
            inputArgs.AddRange(new[] { "-ss", Fmt.Sec(c.SourceIn), "-t", Fmt.Sec(c.SourceLength) });
            if (itsOffset is > Eps) inputArgs.AddRange(new[] { "-itsoffset", Fmt.Sec(itsOffset.Value) });
            // -thread_queue_size est refusé en entrée par FFmpeg ≥ 7 (option de muxeur) : seul -max_muxing_queue_size est utilisé.
            inputArgs.AddRange(new[] { "-i", src.Path });
            return inputCount++;
        }

        var graph = new List<string>();
        string? videoLabel = null;
        StreamInfo? refVideo = null;
        int W = 0, H = 0;
        string fpsText = "25";

        // ── Vidéo ──
        if (vClips.Count > 0)
        {
            foreach (var c in vClips)
            {
                var st = project.Source(c.SourceId)!.Stream(c.StreamIndex);
                if (st == null) continue;
                if (refVideo == null || (long)st.Width * st.Height > (long)refVideo.Width * refVideo.Height) refVideo = st;
            }
            refVideo ??= new StreamInfo { Width = 1920, Height = 1080, FpsText = "25/1", Fps = 25 };
            W = refVideo.Width / 2 * 2;
            H = refVideo.Height / 2 * 2;
            if (project.Width >= 16 && project.Height >= 16) { W = project.Width / 2 * 2; H = project.Height / 2 * 2; }
            if (o.OutWidth >= 16 && o.OutHeight >= 16) { W = o.OutWidth / 2 * 2; H = o.OutHeight / 2 * 2; }
            foreach (var c in vClips)
            {
                var st = project.Source(c.SourceId)!.Stream(c.StreamIndex);
                if (st == null || st.Width <= 0) continue;
                var fit = Math.Min((double)W / st.Width, (double)H / st.Height);
                if (fit > 1.001 && !c.HasTransform) plan.Warnings.Add($"« {c.Name} » ({st.Width}x{st.Height}) est agrandi ×{fit:0.##} vers {W}x{H} (Lanczos) : l'image ne gagne pas en détail.");
                else if (fit < 0.999 && !c.HasTransform) plan.Notes.Add($"« {c.Name} » ({st.Width}x{st.Height}) est réduit ×{fit:0.##} vers {W}x{H} (Lanczos).");
                if (!c.HasTransform && Math.Abs(st.Width * (double)H - st.Height * (double)W) > 0.02 * st.Width * H)
                    plan.Notes.Add($"« {c.Name} » : format d'image différent, bandes noires ajoutées (homothétie conservée).");
            }
            fpsText = refVideo.FpsText.Length > 0 ? refVideo.FpsText : "25";
            if (project.Fps > 0) fpsText = Fmt.FpsRational(project.Fps);
            var pixFilter = o.TenBit || refVideo.IsHdr ? "yuv420p10le" : "yuv420p";
            var overlayFmt = pixFilter == "yuv420p10le" ? "yuv420p10" : "yuv420";

            // Taille et position d'un clip dont l'utilisateur a modifié le placement (échelle 1 = remplit l'image).
            (int w, int h, int x, int y) Place(Clip c)
            {
                var st = project.Source(c.SourceId)!.Stream(c.StreamIndex);
                double sw = st?.Width > 0 ? st.Width : W, sh = st?.Height > 0 ? st.Height : H;
                var fit = Math.Min((double)W / sw, (double)H / sh) * Math.Max(0.02, c.Scale);
                var w = Math.Max(2, (int)Math.Round(sw * fit / 2) * 2);
                var h = Math.Max(2, (int)Math.Round(sh * fit / 2) * 2);
                var x = (int)Math.Round(c.PosX * W - w / 2.0);
                var y = (int)Math.Round(c.PosY * H - h / 2.0);
                return (w, h, x, y);
            }

            // Source entrelacée → bwdif (désentrelacement de qualité, n'agit que sur les images signalées entrelacées).
            // send_frame si la cadence de sortie est celle de la source (1 image par image), send_field sinon (1 image par trame,
            // la cadence est ensuite ramenée par fps) : le mouvement des trames n'est pas perdu avant le changement de cadence.
            var outFps = project.Fps > 0 ? project.Fps : refVideo.Fps;
            var deinterlaced = new HashSet<string>();
            string Deinterlace(StreamInfo? st, Clip c)
            {
                if (st == null || !st.IsInterlaced) return "";
                var same = st.Fps > 0 && Math.Abs(st.Fps - outFps) < 0.01;
                if (deinterlaced.Add(c.SourceId + ":" + c.StreamIndex))
                    plan.Notes.Add($"« {c.Name} » est entrelacé ({st.FieldOrder}) : désentrelacé par bwdif ({(same ? "1 image par image" : "1 image par trame")}) avant l'encodage.");
                return $"bwdif=mode={(same ? "send_frame" : "send_field")}:parity=auto:deint=interlaced,";
            }

            // Clip à pleine image (placement par défaut) ou clip redimensionné/déplacé (image réduite + position).
            string ClipChain(Clip c, int inIdx, string outLabel, double? shiftTo, bool overlayOnly = false)
            {
                var sb = new StringBuilder();
                var cst = project.Source(c.SourceId)!.Stream(c.StreamIndex);
                var deint = Deinterlace(cst, c);
                var pts = c.HasSpeed ? $"setpts=(PTS-STARTPTS)/{c.Speed.ToString("0.######", CultureInfo.InvariantCulture)}" : "setpts=PTS-STARTPTS";
                if (c.HasTransform)
                {
                    var (w, h, _, _) = Place(c);
                    sb.Append($"[{inIdx}:{c.StreamIndex}]{deint}{pts},fps={fpsText},")
                      .Append($"scale={w}:{h}:flags={ScaleFlags},setsar=1,format={pixFilter}");
                }
                else
                {
                    sb.Append($"[{inIdx}:{c.StreamIndex}]{deint}{pts},fps={fpsText},")
                      .Append($"scale={W}:{H}:force_original_aspect_ratio=decrease:flags={ScaleFlags},")
                      .Append($"pad={W}:{H}:(ow-iw)/2:(oh-ih)/2,setsar=1,format={pixFilter}");
                }
                if (shiftTo.HasValue) sb.Append($",setpts=PTS+{Fmt.Sec(shiftTo.Value)}/TB");
                sb.Append($"[{outLabel}]");
                return sb.ToString();
            }

            string GapChain(double dur, string label) =>
                $"color=c=black:s={W}x{H}:r={fpsText}:d={Fmt.Sec(dur)},format={pixFilter},setsar=1[{label}]";

            // Piste du bas : concat avec des « trous » noirs ; pistes supérieures : incrustation clip par clip.
            var bottom = vTracks[0];
            var labels = new List<string>();
            double cursor = 0;
            int n = 0;
            foreach (var c in bottom.Clips.OrderBy(c => c.TimelineStart))
            {
                if (c.TimelineStart > cursor + Eps) { var gl = $"g{n++}"; graph.Add(GapChain(c.TimelineStart - cursor, gl)); labels.Add(gl); }
                var idx = AddClipInput(c, project.Source(c.SourceId)!, true);
                var cl = $"b{n++}";
                if (c.HasTransform)
                {
                    var raw = $"{cl}r";
                    graph.Add(ClipChain(c, idx, raw, null));
                    var (_, _, px, py) = Place(c);
                    graph.Add($"color=c=black:s={W}x{H}:r={fpsText}:d={Fmt.Sec(c.Length)},format={pixFilter},setsar=1[{cl}bg]");
                    graph.Add($"[{cl}bg][{raw}]overlay=x={px}:y={py}:shortest=1:format={overlayFmt},format={pixFilter},setsar=1[{cl}]");
                }
                else graph.Add(ClipChain(c, idx, cl, null));
                labels.Add(cl);
                cursor = c.End;
            }
            if (total > cursor + Eps) { var gl = $"g{n++}"; graph.Add(GapChain(total - cursor, gl)); labels.Add(gl); }
            graph.Add(string.Concat(labels.Select(l => $"[{l}]")) + $"concat=n={labels.Count}:v=1:a=0[vbase]");

            var current = "vbase";
            int ov = 0;
            foreach (var t in vTracks.Skip(1))
                foreach (var c in t.Clips.OrderBy(c => c.TimelineStart))
                {
                    var idx = AddClipInput(c, project.Source(c.SourceId)!, true);
                    var cl = $"o{ov}";
                    graph.Add(ClipChain(c, idx, cl, c.TimelineStart));
                    var next = $"vo{ov}";
                    var (ox, oy) = c.HasTransform ? (Place(c).x, Place(c).y) : (0, 0);
                    graph.Add($"[{current}][{cl}]overlay=x={ox}:y={oy}:eof_action=pass:format={overlayFmt}:enable='between(t,{Fmt.Sec(c.TimelineStart)},{Fmt.Sec(c.End)})'[{next}]");
                    current = next;
                    ov++;
                }
            videoLabel = current;
        }

        // ── Audio ──
        var audioMaps = new List<string>();
        var audioCodecArgs = new List<string>();
        var audioMeta = new List<string>();
        // Égalisation du volume entre passages : gain = cible − volume mesuré (borné), seulement si l'écart le justifie.
        var eqGain = new Dictionary<string, double>();
        if (o.EqualizeLoudness)
        {
            var measured = aTracks.SelectMany(t => t.Clips).Where(c => o.ClipLoudness.ContainsKey(c.Id)).ToList();
            if (measured.Count > 0)
            {
                var lo = measured.Min(c => o.ClipLoudness[c.Id]);
                var hi = measured.Max(c => o.ClipLoudness[c.Id]);
                var totalLen = measured.Sum(c => c.Length);
                var target = o.LoudnessTarget < 0 ? o.LoudnessTarget : measured.Sum(c => o.ClipLoudness[c.Id] * c.Length) / Math.Max(1e-6, totalLen);
                if (o.LoudnessTarget < 0 || hi - lo >= 1.5)
                {
                    foreach (var c in measured)
                    {
                        var g = Math.Clamp(target - o.ClipLoudness[c.Id], -12, 12);
                        if (Math.Abs(g) >= 0.3) eqGain[c.Id] = g;
                    }
                    if (eqGain.Count > 0)
                        plan.Notes.Add($"Volume égalisé à {target:0.#} LUFS (écart initial {hi - lo:0.#} LU) : " +
                            string.Join(" ; ", eqGain.Select(kv => $"« {project.FindClip(kv.Key)?.Name} » {kv.Value:+0.#;-0.#} dB")) + ". Limiteur de crête à −0,5 dBFS.");
                }
                else plan.Notes.Add($"Volume homogène (écart {hi - lo:0.#} LU < 1,5) : aucune égalisation nécessaire.");
            }
        }
        double EqOf(Clip c) => eqGain.TryGetValue(c.Id, out var g) ? g : 0;

        int aOut = 0;
        foreach (var t in aTracks)
        {
            var clips = t.Clips.OrderBy(c => c.TimelineStart).ToList();
            var firstSrc = project.Source(clips[0].SourceId)!;
            var firstSt = firstSrc.Stream(clips[0].StreamIndex);
            int ChOf(Clip c) { var st = project.Source(c.SourceId)?.Stream(c.StreamIndex); return st?.Channels > 0 ? st.Channels : 2; }
            int SrOf(Clip c) { var st = project.Source(c.SourceId)?.Stream(c.StreamIndex); return st?.SampleRate > 0 ? st.SampleRate : 48000; }
            var autoCh = clips.Max(ChOf);
            var tLayout = AudioConvert.Target(o.AudioChannels, autoCh);
            var ch = AudioConvert.Channels(tLayout);
            var sr = o.AudioSampleRate > 0 ? o.AudioSampleRate : clips.Max(SrOf);
            var chMismatch = clips.Any(c => ChOf(c) != ch);
            var srMismatch = clips.Any(c => SrOf(c) != sr);
            if (chMismatch || srMismatch)
            {
                var from = string.Join(" + ", clips.Select(c => AudioConvert.Describe(ChOf(c)) + " " + SrOf(c) / 1000.0 + " kHz").Distinct());
                var up = clips.Any(c => ChOf(c) < ch && ChOf(c) <= 2 && ch >= 6);
                plan.Notes.Add($"Piste {t.Name} : {from} → {AudioConvert.Describe(ch)} {sr / 1000.0} kHz" +
                               (up ? (o.DialogBoost ? " (upmix : voix renforcées sur le canal central, LFE 20–120 Hz, ambiances sur les surround)." : " (upmix : centre non renforcé).") : "."));
            }

            audioMeta.AddRange(new[] { $"-metadata:s:a:{aOut}", $"title={t.Name}" });
            var lang = t.Language.Length == 3 ? t.Language : firstSt?.Language ?? "";
            if (lang.Length == 3) audioMeta.AddRange(new[] { $"-metadata:s:a:{aOut}", $"language={lang}" });

            var canCopy = o.AudioCopyWhenPossible && clips.Count == 1 && Math.Abs(clips[0].GainDb) < 0.001 && Math.Abs(EqOf(clips[0])) < 0.001 && !chMismatch && !srMismatch && !clips[0].HasSpeed
                          && firstSt != null && !(o.Container == ContainerFormat.Mp4 && (Mp4Unfriendly.Contains(firstSt.Codec) || firstSt.Codec.StartsWith("pcm_")));
            if (canCopy)
            {
                var cs = new Seg(clips[0], firstSrc, clips[0].SourceIn, clips[0].SourceOut, false, null, null);
                int idx;
                int map;
                if (NeedsCut(cs))
                {
                    var tmpFile = Path.Combine(plan.TempDir!, $"audio_{aOut}.mkv");
                    plan.Steps.Add(StageStep(cs, $"Extraction audio {t.Name} (copie sans recompression)", tmpFile));
                    if (clips[0].TimelineStart > Eps) inputArgs.AddRange(new[] { "-itsoffset", Fmt.Sec(clips[0].TimelineStart) });
                    inputArgs.AddRange(new[] { "-i", tmpFile });
                    idx = inputCount++;
                    map = 0;
                }
                else
                {
                    if (clips[0].TimelineStart > Eps) inputArgs.AddRange(new[] { "-itsoffset", Fmt.Sec(clips[0].TimelineStart) });
                    inputArgs.AddRange(new[] { "-i", firstSrc.Path });
                    idx = inputCount++;
                    map = clips[0].StreamIndex;
                }
                audioMaps.AddRange(new[] { "-map", $"{idx}:{map}" });
                audioCodecArgs.AddRange(new[] { $"-c:a:{aOut}", "copy" });
                aOut++;
                continue;
            }

            var layout = tLayout;
            var labels = new List<string>();
            double cursor = 0;
            int n = 0;
            foreach (var c in clips)
            {
                if (c.TimelineStart > cursor + Eps)
                {
                    var gl = $"ag{aOut}_{n++}";
                    graph.Add($"anullsrc=r={sr}:cl={layout}:d={Fmt.Sec(c.TimelineStart - cursor)}[{gl}]");
                    labels.Add(gl);
                }
                var idx = AddClipInput(c, project.Source(c.SourceId)!, false);
                var cl = $"ac{aOut}_{n++}";
                var totalGain = c.GainDb + EqOf(c);
                var vol = Math.Abs(totalGain) > 0.001 ? $",volume={totalGain.ToString("0.###", CultureInfo.InvariantCulture)}dB" : "";
                if (Math.Abs(EqOf(c)) > 0.001 || totalGain > 0.001) vol += ",alimiter=limit=0.94:level=disabled";
                var cst = project.Source(c.SourceId)!.Stream(c.StreamIndex);
                AudioConvert.AddChain(graph, $"{idx}:{c.StreamIndex}", cl, $"x{aOut}_{n}", ChOf(c), cst?.ChannelLayout ?? "", layout, SrOf(c), sr, o.DialogBoost, vol, c.Speed, ff?.HasSoxr == true);
                labels.Add(cl);
                cursor = c.End;
            }
            var outLabel = $"aout{aOut}";
            graph.Add(string.Concat(labels.Select(l => $"[{l}]")) + $"concat=n={labels.Count}:v=0:a=1[{outLabel}]");
            audioMaps.AddRange(new[] { "-map", $"[{outLabel}]" });
            string? codecOverride = null;
            if (ch > 6 && o.AudioCodec.ToLowerInvariant() is "ac3" or "eac3")
            {
                codecOverride = "flac";
                plan.Warnings.Add($"Piste {t.Name} : AC-3 / E-AC-3 sont limités à 5.1 ; FLAC est utilisé pour {AudioConvert.Describe(ch)}.");
            }
            audioCodecArgs.AddRange(AudioEncoderArgs(o, aOut, ch, codecOverride));
            aOut++;
        }

        if (videoLabel == null && aOut == 0) throw new InvalidOperationException("Rien à exporter.");

        // ── Encodeur vidéo ──
        var enc = ResolveEncoder(o, hw, plan);
        double? targetKbps = null;
        var rateMode = o.RateMode;
        if (videoLabel != null && rateMode == RateMode.MatchSource)
        {
            var srcBr = vClips.Select(c => VideoBitrate(project.Source(c.SourceId)!, project.Source(c.SourceId)!.Stream(c.StreamIndex))).DefaultIfEmpty(0).Max();
            plan.Notes.Add($"Débit de référence : {srcBr / 1000.0:0} kb/s (la source la plus riche de la timeline) × {Math.Max(1.0, o.BitrateFactor):0.##}.");
            if (srcBr > 0)
            {
                targetKbps = Math.Max(300, srcBr / 1000.0 * Math.Max(1.0, o.BitrateFactor));
                // Agrandissement : plus de pixels à coder, le débit suit (exposant 0,75 : le détail ajouté est faible).
                var refPx = (double)(refVideo?.Width ?? W) * (refVideo?.Height ?? H);
                var ratio = refPx > 0 ? (double)W * H / refPx : 1;
                if (ratio > 1.01)
                {
                    targetKbps *= Math.Pow(ratio, 0.75);
                    plan.Notes.Add($"Débit relevé ×{Math.Pow(ratio, 0.75):0.##} pour la taille de sortie {W}x{H}.");
                }
            }
            else
            {
                rateMode = RateMode.Crf;
                plan.Warnings.Add($"Débit de la source inconnu : passage en qualité constante (CRF {o.Crf}) pour rester au moins au niveau de la source.");
            }
        }

        var tenBit = o.TenBit || (refVideo?.IsHdr ?? false);
        if (tenBit && hw != null && !hw.HasTenBit(enc))
        {
            tenBit = false;
            plan.Warnings.Add($"L'encodeur {enc} ne gère pas le 10 bits sur cette machine : encodage en 8 bits.");
        }
        if (refVideo?.IsHdr == true)
        {
            if (enc == VideoEncoder.X265Cpu && refVideo.MasteringDisplay.Length > 0)
                plan.Notes.Add($"Source HDR10 : couleurs BT.2020/PQ conservées, métadonnées recopiées (mastering display{(refVideo.MaxCll.Length > 0 ? $", MaxCLL/MaxFALL {refVideo.MaxCll}" : "")}).");
            else if (enc == VideoEncoder.X265Cpu)
                plan.Notes.Add("Source HDR : couleurs BT.2020 conservées ; la source ne déclare pas de métadonnées statiques (mastering display / MaxCLL).");
            else
                plan.Warnings.Add("Source HDR : les couleurs sont conservées, mais les métadonnées statiques (MaxCLL, mastering display) ne sont garanties qu'avec x265 (CPU).");
        }

        string FilterOpt(string graphText, PlanStep step)
        {
            if (graphText.Length <= 20000) { step.Args.AddRange(new[] { "-filter_complex", graphText }); return ""; }
            var path = Path.Combine(plan.TempDir!, "graph.txt");
            step.FilesToWrite[path] = graphText;
            step.Args.AddRange(new[] { ff?.MajorVersion >= 7 ? "-/filter_complex" : "-filter_complex_script", path });
            return path;
        }

        var graphText = string.Join(";\n", graph);
        var passLog = "pfav_pass";

        List<string> VideoArgs(int pass) =>
            videoLabel == null ? new List<string>()
            : VideoEncoderArgs(o, enc, rateMode, targetKbps, tenBit, refVideo, hw, pass, passLog, o.Container == ContainerFormat.Mp4);

        if (videoLabel != null && o.TwoPass && enc == VideoEncoder.X265Cpu && rateMode == RateMode.MatchSource)
        {
            var p1 = new PlanStep { Title = "Encodage x265 – passe 1/2 (analyse)", Duration = total, WorkDir = plan.TempDir };
            p1.Args.AddRange(Head());
            p1.Args.AddRange(inputArgs);
            FilterOpt(graphText, p1);
            p1.Args.AddRange(new[] { "-map", $"[{videoLabel}]" });
            p1.Args.AddRange(VideoArgs(1));
            // Les sorties audio filtrées du graphe doivent être consommées (sinon FFmpeg refuse le graphe) : on les envoie au vide.
            var filteredAudio = false;
            for (var i = 0; i + 1 < audioMaps.Count; i += 2)
                if (audioMaps[i + 1].StartsWith('[')) { p1.Args.AddRange(new[] { "-map", audioMaps[i + 1] }); filteredAudio = true; }
            if (filteredAudio) p1.Args.AddRange(new[] { "-c:a", "pcm_s16le" }); else p1.Args.Add("-an");
            p1.Args.AddRange(new[] { "-f", "null", "-" });
            plan.Steps.Add(p1);
        }
        else if (videoLabel != null && o.TwoPass)
            plan.Warnings.Add("Deux passes : seulement disponible avec x265 (CPU) en mode « débit de la source ». Encodage en une passe.");

        var fin = new PlanStep
        {
            Title = videoLabel != null ? (o.TwoPass && enc == VideoEncoder.X265Cpu && rateMode == RateMode.MatchSource ? "Encodage x265 – passe 2/2" : "Encodage HEVC") : "Encodage audio",
            Duration = total,
            WorkDir = plan.TempDir,
        };
        fin.Args.AddRange(Head());
        fin.Args.AddRange(inputArgs);
        var subPlan = SubtitleExport.Plan(project, tracks, o, plan, inputCount);
        fin.Args.AddRange(subPlan.InputArgs);
        if (graph.Count > 0) FilterOpt(graphText, fin);
        if (videoLabel != null)
        {
            fin.Args.AddRange(new[] { "-map", $"[{videoLabel}]" });
            fin.Args.AddRange(VideoArgs(o.TwoPass && enc == VideoEncoder.X265Cpu && rateMode == RateMode.MatchSource ? 2 : 0));
        }
        fin.Args.AddRange(audioMaps);
        fin.Args.AddRange(subPlan.MapArgs);
        fin.Args.AddRange(audioCodecArgs);
        fin.Args.AddRange(subPlan.CodecArgs);
        fin.Args.AddRange(subPlan.MetaArgs);
        fin.Args.AddRange(new[] { "-map_metadata", "-1", "-map_chapters", "-1" });
        fin.Args.AddRange(audioMeta);
        if (o.MaxMuxingQueue > 0) fin.Args.AddRange(new[] { "-max_muxing_queue_size", o.MaxMuxingQueue.ToString(CultureInfo.InvariantCulture) });
        if (o.Threads > 0) fin.Args.AddRange(new[] { "-threads", o.Threads.ToString(CultureInfo.InvariantCulture) });
        if (o.Container == ContainerFormat.Mp4) fin.Args.AddRange(new[] { "-movflags", "+faststart" });
        fin.Args.Add(o.OutputPath);
        plan.Steps.Add(fin);

        var kbpsTxt = targetKbps.HasValue ? $"{targetKbps:0} kb/s" : $"CRF {o.Crf}";
        plan.Summary = $"Encodage {(videoLabel != null ? $"{enc} · {W}x{H} · {(tenBit ? "10" : "8")} bits · {kbpsTxt}" : "audio")} · {Fmt.Timecode(total)}";
    }

    /// <summary>Débit vidéo d'un flux ; s'il n'est pas déclaré (MKV, TS…), estimé à partir du débit du conteneur moins l'audio.</summary>
    public static long VideoBitrate(MediaSource src, StreamInfo? v)
    {
        if (v == null) return 0;
        if (v.BitRate > 0) return v.BitRate;
        if (src.FormatBitRate <= 0) return 0;
        var audio = src.Streams.Where(x => x.Kind == TrackKind.Audio).Sum(x => x.BitRate);
        var est = src.FormatBitRate - audio;
        return est > src.FormatBitRate / 4 ? est : (long)(src.FormatBitRate * 0.9);
    }

    private static VideoEncoder ResolveEncoder(ExportOptions o, HardwareProfile? hw, ExportPlan plan)
    {
        var e = o.Encoder;
        if (e == VideoEncoder.Auto) e = hw?.BestGpuEncoder() is { } g && o.X265Preset is "veryfast" or "faster" or "fast" ? g : VideoEncoder.X265Cpu;
        if (hw != null && e != VideoEncoder.X265Cpu && !hw.Has(e))
        {
            plan.Warnings.Add($"L'encodeur matériel {e} n'est pas disponible sur cette machine : repli sur x265 (CPU).");
            e = VideoEncoder.X265Cpu;
        }
        return e;
    }

    private static List<string> VideoEncoderArgs(ExportOptions o, VideoEncoder enc, RateMode rate, double? kbps, bool tenBit,
        StreamInfo? src, HardwareProfile? hw, int pass, string passLog, bool mp4)
    {
        var a = new List<string>();
        var k = kbps.HasValue ? ((long)Math.Round(kbps.Value)).ToString(CultureInfo.InvariantCulture) + "k" : "";
        var kMax = kbps.HasValue ? ((long)Math.Round(kbps.Value * 1.5)).ToString(CultureInfo.InvariantCulture) + "k" : "";
        var kBuf = kbps.HasValue ? ((long)Math.Round(kbps.Value * 2)).ToString(CultureInfo.InvariantCulture) + "k" : "";
        var crf = o.Crf.ToString(CultureInfo.InvariantCulture);

        switch (enc)
        {
            case VideoEncoder.Nvenc:
            {
                var turing = hw?.PrimaryGpu?.IsNvidiaTuringOrNewer ?? false;
                a.AddRange(new[] { "-c:v", "hevc_nvenc", "-preset", "p7", "-tune", "hq", "-profile:v", tenBit ? "main10" : "main",
                    "-pix_fmt", tenBit ? "p010le" : "yuv420p" });
                if (rate == RateMode.MatchSource && kbps.HasValue) a.AddRange(new[] { "-rc", "vbr", "-b:v", k, "-maxrate", kMax, "-bufsize", kBuf });
                else a.AddRange(new[] { "-rc", "vbr", "-cq", crf, "-b:v", "0" });
                a.AddRange(new[] { "-multipass", "fullres", "-spatial-aq", "1" });
                if (turing) a.AddRange(new[] { "-temporal-aq", "1" });
                if (o.RcLookahead > 0) a.AddRange(new[] { "-rc-lookahead", Math.Min(o.RcLookahead, 32).ToString(CultureInfo.InvariantCulture) });
                break;
            }
            case VideoEncoder.Amf:
                a.AddRange(new[] { "-c:v", "hevc_amf", "-quality", "quality", "-pix_fmt", tenBit ? "p010le" : "nv12" });
                if (rate == RateMode.MatchSource && kbps.HasValue) a.AddRange(new[] { "-rc", "vbr_peak", "-b:v", k, "-maxrate", kMax });
                else a.AddRange(new[] { "-rc", "cqp", "-qp_i", crf, "-qp_p", (o.Crf + 2).ToString(CultureInfo.InvariantCulture) });
                break;
            case VideoEncoder.Qsv:
                a.AddRange(new[] { "-c:v", "hevc_qsv", "-preset", "veryslow", "-pix_fmt", tenBit ? "p010le" : "nv12" });
                if (tenBit) a.AddRange(new[] { "-profile:v", "main10" });
                if (rate == RateMode.MatchSource && kbps.HasValue) a.AddRange(new[] { "-b:v", k, "-maxrate", kMax });
                else a.AddRange(new[] { "-global_quality", crf });
                break;
            default:
            {
                a.AddRange(new[] { "-c:v", "libx265", "-preset", o.X265Preset, "-pix_fmt", tenBit ? "yuv420p10le" : "yuv420p" });
                if (rate == RateMode.MatchSource && kbps.HasValue) a.AddRange(new[] { "-b:v", k });
                else a.AddRange(new[] { "-crf", crf });
                var xp = new List<string> { "log-level=error", "aq-mode=3" };
                // HDR10 : métadonnées statiques écrites explicitement (elles ne survivent pas à tous les graphes de filtres :
                // overlay, anciens FFmpeg) ; hdr10-opt adapte la quantification aux zones sombres/claires du signal PQ.
                if (src?.MasteringDisplay.Length > 0) xp.Add($"master-display={src.MasteringDisplay}");
                if (src?.MaxCll.Length > 0) xp.Add($"max-cll={src.MaxCll}");
                if (src?.IsHdr == true) xp.Add("repeat-headers=1");
                if (src is { IsHdr: true, ColorTransfer: "smpte2084" } && tenBit) xp.Add("hdr10-opt=1");
                if (o.RcLookahead > 0) xp.Add($"rc-lookahead={o.RcLookahead}");
                if (pass == 1) { xp.Add("pass=1"); xp.Add($"stats={passLog}"); }
                if (pass == 2) { xp.Add("pass=2"); xp.Add($"stats={passLog}"); }
                a.AddRange(new[] { "-x265-params", string.Join(':', xp) });
                break;
            }
        }

        if (src != null)
        {
            if (src.ColorSpace.Length > 0 && src.ColorSpace != "unknown") a.AddRange(new[] { "-colorspace", src.ColorSpace });
            if (src.ColorPrimaries.Length > 0 && src.ColorPrimaries != "unknown") a.AddRange(new[] { "-color_primaries", src.ColorPrimaries });
            if (src.ColorTransfer.Length > 0 && src.ColorTransfer != "unknown") a.AddRange(new[] { "-color_trc", src.ColorTransfer });
        }
        if (mp4) a.AddRange(new[] { "-tag:v", "hvc1" });
        return a;
    }

    private static IEnumerable<string> AudioEncoderArgs(ExportOptions o, int idx, int channels, string? codecOverride = null)
    {
        var codec = (codecOverride ?? o.AudioCodec).ToLowerInvariant();
        if (codec == "auto") codec = o.Container == ContainerFormat.Mkv ? "flac" : "aac";
        var i = idx.ToString(CultureInfo.InvariantCulture);
        switch (codec)
        {
            case "ac3": return new[] { $"-c:a:{i}", "ac3", $"-b:a:{i}", channels > 2 ? "640k" : "448k" };
            case "eac3": return new[] { $"-c:a:{i}", "eac3", $"-b:a:{i}", channels > 2 ? "768k" : "384k" };
            case "aac": return new[] { $"-c:a:{i}", "aac", $"-b:a:{i}", channels > 6 ? "768k" : channels > 2 ? "512k" : "320k" };
            default: return new[] { $"-c:a:{i}", "flac", $"-compression_level:a:{i}", "8" };
        }
    }

    private static string LayoutFor(string layout, int channels)
    {
        if (!string.IsNullOrWhiteSpace(layout) && !layout.Contains("unknown", StringComparison.OrdinalIgnoreCase)) return layout;
        return channels switch { 1 => "mono", 2 => "stereo", 3 => "3.0", 4 => "quad", 5 => "5.0", 6 => "5.1", 7 => "6.1", 8 => "7.1", _ => "stereo" };
    }

    private static string[] Head() => new[] { "-y", "-hide_banner", "-nostats", "-progress", "pipe:1" };
}
