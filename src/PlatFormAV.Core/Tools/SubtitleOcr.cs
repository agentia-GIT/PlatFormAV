using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PlatFormAV.Core.Export;
using PlatFormAV.Core.Media;
using PlatFormAV.Core.Models;

namespace PlatFormAV.Core.Tools;

/// <summary>
/// Reconnaissance de texte (Tesseract) des sous-titres image (PGS, VobSub, DVB) : le flux est dessiné par FFmpeg sur un fond noir,
/// seules les images qui changent sont gardées, puis lues en une seule passe par Tesseract. Résultat : fichier SRT.
/// </summary>
public static class SubtitleOcr
{
    /// <summary>Code de langue ISO 639-2 (« fre », « eng »…) → modèle Tesseract.</summary>
    public static string TesseractLang(string? iso, string fallback = "eng")
    {
        if (string.IsNullOrWhiteSpace(iso)) return fallback;
        var k = iso.Trim().ToLowerInvariant();
        return k switch
        {
            "fre" or "fra" or "fr" => "fra",
            "eng" or "en" => "eng",
            "ger" or "deu" or "de" => "deu",
            "spa" or "es" => "spa",
            "ita" or "it" => "ita",
            "por" or "pt" => "por",
            "dut" or "nld" or "nl" => "nld",
            "rus" or "ru" => "rus",
            "pol" or "pl" => "pol",
            "tur" or "tr" => "tur",
            "swe" or "sv" => "swe",
            "nor" or "no" => "nor",
            "dan" or "da" => "dan",
            "fin" or "fi" => "fin",
            "cze" or "ces" or "cs" => "ces",
            "hun" or "hu" => "hun",
            "gre" or "ell" or "el" => "ell",
            "heb" or "he" => "heb",
            "ara" or "ar" => "ara",
            "jpn" or "ja" => "jpn",
            "kor" or "ko" => "kor",
            "chi" or "zho" or "zh" => "chi_sim",
            "ukr" or "uk" => "ukr",
            "rum" or "ron" or "ro" => "ron",
            "bul" or "bg" => "bul",
            "hrv" or "hr" => "hrv",
            "vie" or "vi" => "vie",
            "tha" or "th" => "tha",
            "ind" or "id" => "ind",
            _ => fallback,
        };
    }

    public static string CleanText(string t)
    {
        var lines = t.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            l = Regex.Replace(l, @"\s{2,}", " ");
            l = l.Replace("|", "I");
            l = Regex.Replace(l, @"^[\-–]\s*", "- ");
            lines[i] = l;
        }
        return string.Join("\n", lines);
    }

    /// <summary>Découpe la sortie de Tesseract (pages séparées par un saut de page) en textes, une entrée par image.</summary>
    public static List<string> SplitPages(string output, int expected)
    {
        var pages = output.Replace("\r", "").Split('\f').ToList();
        // Une dernière page vide est produite après le dernier \f.
        while (pages.Count > expected && string.IsNullOrWhiteSpace(pages[^1])) pages.RemoveAt(pages.Count - 1);
        while (pages.Count < expected) pages.Add("");
        return pages;
    }

    /// <summary>Construit les sous-titres : une image « non vide » commence un sous-titre qui se termine à l'image suivante.</summary>
    public static List<Cue> BuildCues(IReadOnlyList<double> times, IReadOnlyList<bool> blank, IReadOnlyList<string> texts, double endOfStream)
    {
        var cues = new List<Cue>();
        for (var i = 0; i < times.Count; i++)
        {
            if (blank[i]) continue;
            var text = CleanText(texts[i]);
            if (text.Length == 0) continue;
            var end = i + 1 < times.Count ? times[i + 1] : endOfStream;
            if (end <= times[i] + 0.05) end = times[i] + 1.0;
            // Même texte qui continue sur l'image suivante (effet de fondu) : on fusionne.
            if (cues.Count > 0 && cues[^1].Text == text && times[i] - cues[^1].End < 0.3) { cues[^1] = cues[^1] with { End = end }; continue; }
            cues.Add(new Cue(times[i], end, text));
        }
        return cues;
    }

    public sealed record OcrResult(string SrtPath, int CueCount, string Language);

    /// <param name="progress">0..1</param>
    public static async Task<OcrResult> RunAsync(FfTools ff, string codecDir, MediaSource src, int streamIndex, string outSrt, string? language,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var tess = ExtraTools.FindTesseract(codecDir) ?? throw new InvalidOperationException("Tesseract n'est pas installé (Paramètres → Outils complémentaires).");
        var st = src.Streams.FirstOrDefault(s => s.Index == streamIndex && s.Kind == TrackKind.Subtitle) ?? throw new InvalidOperationException("Flux de sous-titres introuvable.");
        var vid = src.Streams.FirstOrDefault(s => s.Kind == TrackKind.Video);
        int w = st.Width > 0 ? st.Width : vid?.Width > 0 ? vid.Width : 1920;
        int h = st.Height > 0 ? st.Height : vid?.Height > 0 ? vid.Height : 1080;
        w = w / 2 * 2; h = h / 2 * 2;
        var tessdata = ExtraTools.FindTessdata(codecDir, tess);
        var installed = ExtraTools.InstalledLanguages(codecDir, tess);
        var lang = TesseractLang(language, installed.Contains("eng") || installed.Count == 0 ? "eng" : installed[0]);
        if (installed.Count > 0 && !installed.Contains(lang))
            lang = installed.Contains("eng") ? "eng" : installed[0];

        var work = Path.Combine(Path.GetTempPath(), "PlatFormAV_ocr_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        try
        {
            // 1) Dessin des sous-titres sur fond noir, une image à chaque changement, instants lus via showinfo.
            var times = new List<double>();
            var total = Math.Max(1, src.Duration);
            var rx = new Regex(@"pts_time:\s*([0-9.]+)", RegexOptions.Compiled);
            var ffargs = new List<string>
            {
                "-hide_banner", "-nostdin", "-y", "-v", "info",
                "-f", "lavfi", "-i", string.Create(CultureInfo.InvariantCulture, $"color=c=black:s={w}x{h}:r=10:d={Fmt.Sec(total + 1)}"),
                "-i", src.Path,
                "-filter_complex", string.Create(CultureInfo.InvariantCulture, $"[0:v][1:{st.Index}]overlay=shortest=1:format=auto,format=gray,mpdecimate=hi=1:lo=1:frac=0,showinfo,negate"),
                "-an", "-sn", "-fps_mode", "vfr", "-pix_fmt", "gray", "-compression_level", "1", Path.Combine(work, "p%06d.png"),
            };
            // Le flux est désigné par son index absolu : « 1:<index> » n'existe pas, on utilise la sélection par type + rang.
            var rank = src.Streams.Where(s => s.Kind == TrackKind.Subtitle).ToList().FindIndex(s => s.Index == st.Index);
            ffargs[ffargs.IndexOf("-filter_complex") + 1] = ffargs[ffargs.IndexOf("-filter_complex") + 1].Replace($"[1:{st.Index}]", $"[1:s:{Math.Max(0, rank)}]");
            var r = await ProcessRunner.RunAsync(ff.FfmpegPath, ffargs, ct, null, line =>
            {
                var m = rx.Match(line);
                if (m.Success && line.Contains("Parsed_showinfo") || m.Success && line.Contains("showinfo"))
                {
                    var t = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                    times.Add(t);
                    progress?.Report(Math.Min(0.45, t / total * 0.45));
                }
            }, ProcessPriorityClass.BelowNormal);
            var files = Directory.GetFiles(work, "p*.png").OrderBy(f => f, StringComparer.Ordinal).ToList();
            if (r.ExitCode != 0 && files.Count == 0) throw new InvalidOperationException("FFmpeg n'a pas pu dessiner les sous-titres : " + Tail(r.StdErr));
            if (files.Count == 0) throw new InvalidOperationException("Aucun sous-titre image trouvé dans ce flux.");
            if (times.Count != files.Count)
                times = times.Take(files.Count).ToList();
            while (times.Count < files.Count) times.Add(times.Count > 0 ? times[^1] + 1 : 0);

            // 2) Image « vide » de référence : même taille, même compression → comparaison de taille exacte (rapide).
            var blankRef = Path.Combine(work, "blank.png");
            var rb = await ProcessRunner.RunAsync(ff.FfmpegPath, new[]
            {
                "-hide_banner", "-nostdin", "-y", "-v", "error", "-f", "lavfi", "-i", $"color=c=black:s={w}x{h}", "-vf", "format=gray,negate", "-frames:v", "1",
                "-pix_fmt", "gray", "-compression_level", "1", blankRef,
            }, ct);
            var blankSize = File.Exists(blankRef) ? new FileInfo(blankRef).Length : -1;
            var blank = files.Select(f => new FileInfo(f).Length == blankSize).ToList();

            // 3) Une seule exécution de Tesseract sur la liste des images non vides.
            var toRead = files.Where((f, i) => !blank[i]).ToList();
            var texts = Enumerable.Repeat("", files.Count).ToList();
            if (toRead.Count > 0)
            {
                var list = Path.Combine(work, "list.txt");
                await File.WriteAllLinesAsync(list, toRead, new UTF8Encoding(false), ct);
                var outBase = Path.Combine(work, "ocr");
                var targs = new List<string> { list, outBase, "-l", lang, "--psm", "6", "-c", "preserve_interword_spaces=0" };
                if (tessdata != null) { targs.Add("--tessdata-dir"); targs.Add(tessdata); }
                var tr = await RunTesseractAsync(tess, targs, tessdata, ct, line => { });
                if (tr.ExitCode != 0 && !File.Exists(outBase + ".txt")) throw new InvalidOperationException("Tesseract a échoué : " + Tail(tr.StdErr));
                progress?.Report(0.95);
                var pages = SplitPages(await File.ReadAllTextAsync(outBase + ".txt", Encoding.UTF8, ct), toRead.Count);
                var k = 0;
                for (var i = 0; i < files.Count; i++) if (!blank[i]) texts[i] = pages[k++];
            }

            var cues = BuildCues(times, blank, texts, Math.Max(times[^1] + 2, src.Duration));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outSrt))!);
            await File.WriteAllTextAsync(outSrt, SubtitleExport.FormatSrt(cues), new UTF8Encoding(false), ct);
            progress?.Report(1);
            return new OcrResult(outSrt, cues.Count, lang);
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    private static Task<ProcResult> RunTesseractAsync(string exe, List<string> args, string? tessdata, CancellationToken ct, Action<string> onLine)
    {
        // TESSDATA_PREFIX est nécessaire quand tesseract.exe est déplacé ; --tessdata-dir le couvre déjà.
        if (tessdata != null) Environment.SetEnvironmentVariable("TESSDATA_PREFIX", tessdata);
        Environment.SetEnvironmentVariable("OMP_THREAD_LIMIT", Math.Max(1, Environment.ProcessorCount / 2).ToString(CultureInfo.InvariantCulture));
        return ProcessRunner.RunAsync(exe, args, ct, null, onLine, ProcessPriorityClass.BelowNormal, Path.GetDirectoryName(exe));
    }

    private static string Tail(string s) { s = s.Trim(); return s.Length > 600 ? s[^600..] : s; }
}
