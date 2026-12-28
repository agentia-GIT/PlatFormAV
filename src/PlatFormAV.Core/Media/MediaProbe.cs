using System.Globalization;
using System.Text.Json;
using PlatFormAV.Core.Models;

namespace PlatFormAV.Core.Media;

public static class MediaProbe
{
    public static async Task<MediaSource> ProbeAsync(FfTools ff, string path, CancellationToken ct = default)
    {
        var r = await ProcessRunner.RunAsync(ff.FfprobePath,
            new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", path }, ct).ConfigureAwait(false);
        if (r.ExitCode != 0)
            throw new InvalidOperationException($"ffprobe a échoué pour « {path} » : {r.StdErr.Trim()}");
        var src = ParseJson(r.StdOut, path);
        await ReadHdrFramesAsync(ff, src, ct).ConfigureAwait(false);
        // Un fichier de sous-titres texte (.srt…) n'annonce pas de durée : on la déduit du dernier paquet.
        if (src.Duration <= 0 && src.Streams.Count > 0 && src.Streams.All(s => s.Kind == TrackKind.Subtitle))
        {
            var pk = await ProcessRunner.RunAsync(ff.FfprobePath,
                new[] { "-v", "error", "-select_streams", "s:0", "-show_entries", "packet=pts_time,duration_time", "-of", "csv=p=0", path }, ct).ConfigureAwait(false);
            double end = 0;
            foreach (var line in pk.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Trim().Split(',');
                if (parts.Length > 0 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
                {
                    var d = parts.Length > 1 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var dd) ? dd : 0;
                    end = Math.Max(end, t + d);
                }
            }
            if (end > 0) src.Duration = end;
        }
        return src;
    }

    /// <summary>
    /// Complète les flux déjà sondés par d'anciennes versions (champs de qualité absents) : ordre des trames et métadonnées HDR.
    /// Sans effet si le flux a déjà été sondé. Retourne vrai si quelque chose a changé.
    /// </summary>
    public static async Task<bool> EnrichAsync(FfTools ff, MediaSource src, CancellationToken ct = default)
    {
        if (!src.Streams.Any(s => s.Kind == TrackKind.Video && s.FieldOrder.Length == 0)) return false;
        if (!File.Exists(src.Path)) return false;
        var fresh = await ProbeAsync(ff, src.Path, ct).ConfigureAwait(false);
        var changed = false;
        foreach (var v in src.Streams.Where(s => s.Kind == TrackKind.Video && s.FieldOrder.Length == 0))
        {
            var f = fresh.Streams.FirstOrDefault(x => x.Index == v.Index && x.Kind == TrackKind.Video);
            if (f == null) continue;
            v.FieldOrder = f.FieldOrder.Length > 0 ? f.FieldOrder : "unknown";
            v.MasteringDisplay = f.MasteringDisplay;
            v.MaxCll = f.MaxCll;
            changed = true;
        }
        return changed;
    }

    /// <summary>Les métadonnées HDR10 (mastering display, MaxCLL) sont portées par la première image : lecture d'une seule image.</summary>
    private static async Task ReadHdrFramesAsync(FfTools ff, MediaSource src, CancellationToken ct)
    {
        foreach (var v in src.Streams.Where(s => s.Kind == TrackKind.Video && s.ColorTransfer == "smpte2084" && s.MasteringDisplay.Length == 0))
        {
            try
            {
                var r = await ProcessRunner.RunAsync(ff.FfprobePath, new[]
                {
                    "-v", "error", "-select_streams", v.Index.ToString(CultureInfo.InvariantCulture), "-read_intervals", "%+#1",
                    "-show_frames", "-show_entries", "frame=side_data_list", "-print_format", "json", src.Path,
                }, ct).ConfigureAwait(false);
                if (r.ExitCode != 0) continue;
                using var doc = JsonDocument.Parse(r.StdOut);
                if (doc.RootElement.TryGetProperty("frames", out var frames) && frames.GetArrayLength() > 0
                    && frames[0].TryGetProperty("side_data_list", out var list))
                    ApplyHdrSideData(list, v);
            }
            catch (JsonException) { /* sonde HDR facultative */ }
        }
    }

    /// <summary>Extrait « Mastering display metadata » et « Content light level metadata » d'une side_data_list ffprobe.</summary>
    public static void ApplyHdrSideData(JsonElement list, StreamInfo si)
    {
        if (list.ValueKind != JsonValueKind.Array) return;
        foreach (var d in list.EnumerateArray())
        {
            var type = Str(d, "side_data_type");
            if (type.StartsWith("Mastering display", StringComparison.OrdinalIgnoreCase))
            {
                double Chroma(string n) => Frac(d, n) * 50000.0;
                double Lum(string n) => Frac(d, n) * 10000.0;
                string I(double v) => ((long)Math.Round(v)).ToString(CultureInfo.InvariantCulture);
                var ok = d.TryGetProperty("max_luminance", out _) && d.TryGetProperty("red_x", out _);
                if (ok)
                    si.MasteringDisplay = $"G({I(Chroma("green_x"))},{I(Chroma("green_y"))})B({I(Chroma("blue_x"))},{I(Chroma("blue_y"))})"
                        + $"R({I(Chroma("red_x"))},{I(Chroma("red_y"))})WP({I(Chroma("white_point_x"))},{I(Chroma("white_point_y"))})"
                        + $"L({I(Lum("max_luminance"))},{I(Lum("min_luminance"))})";
            }
            else if (type.StartsWith("Content light level", StringComparison.OrdinalIgnoreCase))
            {
                var cll = Int(d, "max_content");
                var fall = Int(d, "max_average");
                if (cll > 0 || fall > 0) si.MaxCll = $"{cll.ToString(CultureInfo.InvariantCulture)},{fall.ToString(CultureInfo.InvariantCulture)}";
            }
        }
    }

    private static double Frac(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        var t = v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        var parts = t.Split('/');
        if (parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d != 0) return n / d;
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? x : 0;
    }

    public static MediaSource ParseJson(string json, string path)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var src = new MediaSource { Path = path };

        if (root.TryGetProperty("format", out var fmt))
        {
            src.Duration = Dbl(fmt, "duration");
            src.StartTime = Dbl(fmt, "start_time");
            src.FormatBitRate = (long)Dbl(fmt, "bit_rate");
            src.FormatName = Str(fmt, "format_name");
        }

        if (root.TryGetProperty("streams", out var streams))
        {
            foreach (var s in streams.EnumerateArray())
            {
                var type = Str(s, "codec_type");
                if (type != "video" && type != "audio" && type != "subtitle") continue;
                if (s.TryGetProperty("disposition", out var disp) && Int(disp, "attached_pic") == 1) continue;

                var si = new StreamInfo
                {
                    Index = Int(s, "index"),
                    Kind = type == "video" ? TrackKind.Video : type == "subtitle" ? TrackKind.Subtitle : TrackKind.Audio,
                    Codec = Str(s, "codec_name"),
                    Profile = Str(s, "profile"),
                    Duration = Dbl(s, "duration"),
                    BitRate = (long)Dbl(s, "bit_rate"),
                };

                if (s.TryGetProperty("tags", out var tags))
                {
                    si.Language = Str(tags, "language");
                    si.Title = Str(tags, "title");
                    if (si.BitRate == 0) si.BitRate = (long)Dbl(tags, "BPS");
                }

                if (si.Kind == TrackKind.Subtitle)
                {
                    si.Width = Int(s, "width");
                    si.Height = Int(s, "height");
                }

                if (si.Kind == TrackKind.Video)
                {
                    si.Width = Int(s, "width");
                    si.Height = Int(s, "height");
                    si.PixFmt = Str(s, "pix_fmt");
                    var rfr = Str(s, "r_frame_rate");
                    var afr = Str(s, "avg_frame_rate");
                    var (txt, val) = ParseRate(rfr);
                    var (atxt, aval) = ParseRate(afr);
                    // r_frame_rate peut être absurde (ex. 90000/1) : on retombe alors sur avg_frame_rate.
                    if (val <= 0 || val > 240) { txt = atxt; val = aval; }
                    si.Fps = val > 0 ? val : 25;
                    si.FpsText = val > 0 ? txt : "25/1";
                    si.ColorSpace = Str(s, "color_space");
                    si.ColorTransfer = Str(s, "color_transfer");
                    si.ColorPrimaries = Str(s, "color_primaries");
                    si.ColorRange = Str(s, "color_range");
                    si.FieldOrder = Str(s, "field_order");
                    if (si.FieldOrder.Length == 0) si.FieldOrder = "unknown";   // sondé, ordre non signalé
                    if (s.TryGetProperty("side_data_list", out var sdl)) ApplyHdrSideData(sdl, si);
                    var raw = Int(s, "bits_per_raw_sample");
                    si.BitDepth = raw > 0 ? raw : DepthFromPixFmt(si.PixFmt);
                }
                else if (si.Kind == TrackKind.Audio)
                {
                    si.Channels = Int(s, "channels");
                    si.ChannelLayout = Str(s, "channel_layout");
                    si.SampleRate = (int)Dbl(s, "sample_rate");
                }

                if (si.Duration <= 0) si.Duration = src.Duration;
                src.Streams.Add(si);
            }
        }

        // Débit vidéo inconnu (fréquent en MKV) : on le déduit du débit global moins l'audio connu.
        foreach (var v in src.Streams.Where(x => x.Kind == TrackKind.Video && x.BitRate <= 0))
        {
            var audio = src.Streams.Where(x => x.Kind == TrackKind.Audio).Sum(x => x.BitRate);
            if (src.FormatBitRate > audio)
                v.BitRate = (long)((src.FormatBitRate - audio) * 0.98);
        }
        return src;
    }

    public static int DepthFromPixFmt(string pix)
    {
        if (pix.Contains("p010") || pix.Contains("10le") || pix.Contains("10be")) return 10;
        if (pix.Contains("12le") || pix.Contains("12be")) return 12;
        return 8;
    }

    private static (string, double) ParseRate(string r)
    {
        var parts = r.Split('/');
        if (parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            && d > 0)
            return (r, n / d);
        return ("", 0);
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int Int(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.GetInt32();
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return i;
        return 0;
    }

    private static double Dbl(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind == JsonValueKind.String
            && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }
}

/// <summary>Index des images clés d'un flux vidéo : sert à aligner les coupes sans recompression.</summary>
public sealed class KeyframeIndex
{
    private const double Tol = 0.0005;
    /// <summary>Instants d'affichage (pts) des images clés, triés.</summary>
    public double[] Times { get; }
    /// <summary>Instants de décodage (dts) correspondants (même ordre que <see cref="Times"/>).</summary>
    public double[] Dts { get; }

    public KeyframeIndex(IEnumerable<double> times) : this(times.Select(t => (t, t))) { }

    public KeyframeIndex(IEnumerable<(double Pts, double Dts)> entries)
    {
        var sorted = entries.GroupBy(e => e.Pts).Select(g => g.First()).OrderBy(e => e.Pts).ToArray();
        Times = sorted.Select(e => e.Pts).ToArray();
        Dts = sorted.Select(e => e.Dts).ToArray();
    }

    private int PrevIndex(double t)
    {
        int lo = 0, hi = Times.Length - 1, ans = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (Times[mid] <= t + Tol) { ans = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return ans;
    }

    /// <summary>Dernière image clé ≤ t (ou la première image clé si t la précède).</summary>
    public double PrevAtOrBefore(double t)
    {
        if (Times.Length == 0) return t;
        var i = PrevIndex(t);
        return i < 0 ? Times[0] : Times[i];
    }

    /// <summary>Instant de décodage de l'image clé située à <paramref name="pts"/> (la plus proche).</summary>
    public double DtsOf(double pts)
    {
        if (Times.Length == 0) return pts;
        var i = PrevIndex(pts + Tol);
        return Dts[i < 0 ? 0 : i];
    }

    /// <summary>Première image clé strictement après t, ou null s'il n'y en a plus.</summary>
    public double? NextAfter(double t)
    {
        foreach (var k in Times) if (k > t + Tol) return k;
        return null;
    }

    public double Nearest(double t)
    {
        if (Times.Length == 0) return t;
        var p = PrevAtOrBefore(t);
        var n = NextAfter(t);
        return n.HasValue && n.Value - t < t - p ? n.Value : p;
    }

    public static KeyframeIndex ParsePackets(string csv, double startTime = 0)
    {
        var list = new List<(double, double)>();
        foreach (var line in csv.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split(',');
            if (parts.Length < 2) continue;
            var flags = parts[^1];
            if (!flags.StartsWith('K')) continue;
            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var pts)) continue;
            var dts = parts.Length >= 3 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : pts;
            list.Add((pts - startTime, dts - startTime));
        }
        return new KeyframeIndex(list);
    }

    /// <param name="startTime">start_time du conteneur : les instants renvoyés sont relatifs à cette valeur (comme -ss).</param>
    public static async Task<KeyframeIndex> LoadAsync(FfTools ff, string path, int streamIndex, double startTime = 0, CancellationToken ct = default)
    {
        var r = await ProcessRunner.RunAsync(ff.FfprobePath, new[]
        {
            "-v", "error", "-select_streams", streamIndex.ToString(CultureInfo.InvariantCulture),
            "-show_entries", "packet=pts_time,dts_time,flags", "-of", "csv=p=0", path,
        }, ct).ConfigureAwait(false);
        return ParsePackets(r.StdOut, startTime);
    }
}
