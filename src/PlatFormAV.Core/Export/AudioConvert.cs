using System.Globalization;

namespace PlatFormAV.Core.Export;

/// <summary>
/// Conversions de canaux audio pour l'export : vrai upmix mono/stéréo → 5.1 / 7.1 (centre voix renforcé, LFE 20–120 Hz,
/// ambiances décorrélées vers les surround), downmix pondéré (centre favorisé), remise à niveau de fréquence d'échantillonnage.
/// </summary>
public static class AudioConvert
{
    public const string L51 = "5.1(side)";
    public const string L71 = "7.1";

    public static int Channels(string layout) => layout switch { "mono" => 1, "stereo" => 2, L51 => 6, L71 => 8, _ => 2 };

    /// <summary>Disposition cible pour un choix de l'utilisateur (auto, mono, stereo, 5.1, 7.1).</summary>
    public static string Target(string choice, int autoChannels) => choice.ToLowerInvariant() switch
    {
        "mono" => "mono",
        "stereo" => "stereo",
        "5.1" => L51,
        "7.1" => L71,
        _ => autoChannels <= 1 ? "mono" : autoChannels == 2 ? "stereo" : autoChannels <= 6 ? L51 : L71,
    };

    public static string Describe(int ch) => ch switch { 1 => "mono", 2 => "stéréo", 6 => "5.1", 8 => "7.1", _ => ch + " canaux" };

    /// <summary>Changement de vitesse sans changement de hauteur (atempo, chaîné car limité à 0,5–2 par étage).</summary>
    private static string Tempo(double speed)
    {
        if (Math.Abs(speed - 1) < 1e-4) return "";
        var sb = new System.Text.StringBuilder();
        var s = speed;
        while (s > 2.0) { sb.Append(",atempo=2.0"); s /= 2.0; }
        while (s < 0.5) { sb.Append(",atempo=0.5"); s /= 0.5; }
        sb.Append(",atempo=").Append(s.ToString("0.#######", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    private static string G(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>
    /// Ajoute au graphe la chaîne [<paramref name="inLabel"/>] → [<paramref name="outLabel"/>] ; <paramref name="tail"/> est un filtre final optionnel (gain).
    /// </summary>
    public static void AddChain(List<string> g, string inLabel, string outLabel, string id, int inCh, string inLayout,
        string target, int srcRate, int outRate, bool voice, string tail = "", double speed = 1.0, bool soxr = false)
    {
        var tCh = Channels(target);
        var pre = $"{id}p";
        var head = $"[{inLabel}]asetpts=PTS-STARTPTS" + Tempo(speed);
        var back51 = inLayout == "5.1";   // 5.1 « arrière » (FL FR FC LFE BL BR)

        if (inCh == tCh)
            g.Add($"{head},aformat=channel_layouts={target}[{pre}]");
        else if (inCh == 1 && tCh == 2)
            g.Add($"{head},pan=stereo|FL=c0|FR=c0[{pre}]");
        else if (inCh == 2 && tCh == 1)
            g.Add($"{head},pan=mono|c0=0.5*c0+0.5*c1[{pre}]");
        else if (inCh <= 2 && tCh >= 6)
            Surround(g, head, pre, id, inCh, tCh, voice);
        else if (inCh == 6 && tCh == 2)
            g.Add($"{head},pan=stereo|FL<0.6*c0+0.85*c2+0.45*c4+0.25*c3|FR<0.6*c1+0.85*c2+0.45*c5+0.25*c3,alimiter=limit=0.97[{pre}]");
        else if (inCh == 8 && tCh == 2)
            g.Add($"{head},pan=stereo|FL<0.55*c0+0.85*c2+0.3*c4+0.35*c6+0.25*c3|FR<0.55*c1+0.85*c2+0.3*c5+0.35*c7+0.25*c3,alimiter=limit=0.97[{pre}]");
        else if (inCh == 6 && tCh == 8)
            g.Add(back51
                ? $"{head},pan=7.1|FL=c0|FR=c1|FC=c2|LFE=c3|BL=c4|BR=c5|SL=0.6*c4|SR=0.6*c5[{pre}]"
                : $"{head},pan=7.1|FL=c0|FR=c1|FC=c2|LFE=c3|SL=c4|SR=c5|BL=0.6*c4|BR=0.6*c5[{pre}]");
        else
            g.Add($"{head},aformat=channel_layouts={target}[{pre}]");   // matrice par défaut de swresample

        // libsoxr (précision 28 bits) rejette l'aliasing ~7 dB mieux que le filtre swr réglé à la main (mesure : 23 kHz → 44,1 kHz,
        // −79,5 dB contre −72 dB) ; sans libsoxr dans le build, repli sur swr avec filtre long.
        var rs = srcRate == outRate ? ""
            : soxr ? $"aresample={outRate}:resampler=soxr:precision=28,"
            : $"aresample={outRate}:filter_size=64:cutoff=0.97:phase_shift=15,";
        g.Add($"[{pre}]{rs}aformat=sample_fmts=fltp:sample_rates={outRate}:channel_layouts={target}{tail}[{outLabel}]");
    }

    private static void Surround(List<string> g, string head, string pre, string id, int inCh, int tCh, bool voice)
    {
        var eight = tCh == 8;
        var lay = eight ? L71 : L51;
        string matrix;
        if (inCh == 1)
        {
            matrix = "FL=0.35*c0|FR=0.35*c0|FC=c0|LFE=0.5*c0|SL=0.2*c0|SR=0.2*c0" + (eight ? "|BL=0.15*c0|BR=0.15*c0" : "");
        }
        else
        {
            // Centre = signal commun (voix, dialogues) ; avant = signal d'origine allégé du centre ; surround = différence (ambiances).
            matrix = "FL=0.83*c0-0.17*c1|FR=0.83*c1-0.17*c0|FC=0.5*c0+0.5*c1|LFE=0.5*c0+0.5*c1|SL=0.5*c0-0.5*c1|SR=0.5*c1-0.5*c0"
                   + (eight ? "|BL=0.35*c0-0.35*c1|BR=0.35*c1-0.35*c0" : "");
        }
        var raw = $"{id}r";
        g.Add($"{head},pan={lay}|{matrix}[{raw}]");

        var names = eight ? new[] { "FL", "FR", "FC", "LFE", "BL", "BR", "SL", "SR" } : new[] { "FL", "FR", "FC", "LFE", "SL", "SR" };
        var outs = string.Concat(names.Select(n => $"[{id}{n}]"));
        g.Add($"[{raw}]channelsplit=channel_layout={lay}{outs}");

        string fc = voice
            ? "highpass=f=90,equalizer=f=2800:width_type=q:w=0.9:g=3,acompressor=threshold=0.1:ratio=2.5:attack=10:release=160:makeup=1.6,alimiter=limit=0.95"
            : "highpass=f=60";
        foreach (var n in names)
        {
            var f = n switch
            {
                "FC" => fc,
                "LFE" => "highpass=f=20,lowpass=f=120",
                "SL" => "highpass=f=150,lowpass=f=14000,adelay=18,volume=-2dB",
                "SR" => "highpass=f=150,lowpass=f=14000,adelay=24,volume=-2dB",
                "BL" => "highpass=f=150,lowpass=f=12000,adelay=32,volume=-4dB",
                "BR" => "highpass=f=150,lowpass=f=12000,adelay=40,volume=-4dB",
                _ => "anull",
            };
            g.Add($"[{id}{n}]{f}[{id}{n}o]");
        }
        var map = string.Join("|", names.Select((n, i) => $"{i}.0-{n}"));
        g.Add(string.Concat(names.Select(n => $"[{id}{n}o]")) + $"join=inputs={names.Length}:channel_layout={lay}:map={map}[{pre}]");
    }
}
