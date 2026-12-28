using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using PlatFormAV.Core.Perf;

namespace PlatFormAV.Core.Models;

public enum TrackKind { Video, Audio, Subtitle }

/// <summary>Un flux (vidéo ou audio) d'un fichier source, tel que vu par ffprobe.</summary>
public sealed class StreamInfo
{
    public int Index { get; set; }
    public TrackKind Kind { get; set; }
    public string Codec { get; set; } = "";
    public string Profile { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public double Fps { get; set; }
    /// <summary>Cadence exacte sous forme rationnelle (ex. 24000/1001).</summary>
    public string FpsText { get; set; } = "";
    public string PixFmt { get; set; } = "";
    public int BitDepth { get; set; } = 8;
    public string ColorSpace { get; set; } = "";
    public string ColorTransfer { get; set; } = "";
    public string ColorPrimaries { get; set; } = "";
    public string ColorRange { get; set; } = "";
    /// <summary>Ordre des trames signalé par ffprobe (progressive, tt, bb, tb, bt ; vide = non sondé).</summary>
    public string FieldOrder { get; set; } = "";
    /// <summary>Métadonnées HDR10 statiques au format x265 : G(x,y)B(x,y)R(x,y)WP(x,y)L(max,min) ; vide si absentes.</summary>
    public string MasteringDisplay { get; set; } = "";
    /// <summary>MaxCLL,MaxFALL au format x265 (« 1000,400 ») ; vide si absents.</summary>
    public string MaxCll { get; set; } = "";
    public int Channels { get; set; }
    public string ChannelLayout { get; set; } = "";
    public int SampleRate { get; set; }
    /// <summary>Débit en bits/s (0 si inconnu).</summary>
    public long BitRate { get; set; }
    public string Language { get; set; } = "";
    public string Title { get; set; } = "";
    public double Duration { get; set; }

    /// <summary>Sous-titres image (PGS, VobSub, DVB) : non convertibles en texte.</summary>
    [JsonIgnore]
    public bool IsBitmapSubtitle => Kind == TrackKind.Subtitle && Codec is "hdmv_pgs_subtitle" or "dvd_subtitle" or "dvb_subtitle" or "xsub";

    /// <summary>Vidéo entrelacée (trames séparées) : demande un désentrelacement avant un encodage progressif.</summary>
    [JsonIgnore]
    public bool IsInterlaced => Kind == TrackKind.Video && FieldOrder is "tt" or "bb" or "tb" or "bt";

    [JsonIgnore]
    public bool IsHdr => ColorTransfer is "smpte2084" or "arib-std-b67";

    [JsonIgnore]
    public string Summary => Kind == TrackKind.Video
        ? $"{Codec.ToUpperInvariant()} {Width}x{Height} {Fps.ToString("0.###", CultureInfo.InvariantCulture)} fps {BitDepth}-bit"
        : Kind == TrackKind.Subtitle
        ? $"{Codec.ToUpperInvariant()}" + (Language.Length > 0 ? $" [{Language}]" : "") + (Title.Length > 0 ? $" « {Title} »" : "")
        : $"{Codec.ToUpperInvariant()} {Channels}ch {SampleRate / 1000.0:0.#} kHz" + (Language.Length > 0 ? $" [{Language}]" : "");
}

public sealed class MediaSource
{
    public string Id { get; set; } = NewId();
    public string Path { get; set; } = "";
    public double Duration { get; set; }
    /// <summary>
    /// start_time du conteneur. Le « temps source » de l'application est toujours exprimé relativement à cette valeur,
    /// comme le fait l'option -ss de ffmpeg.
    /// </summary>
    public double StartTime { get; set; }
    public long FormatBitRate { get; set; }
    public string FormatName { get; set; } = "";
    public List<StreamInfo> Streams { get; set; } = new();

    public static string NewId() => Guid.NewGuid().ToString("N")[..10];

    /// <summary>Résumé des flux pour le panneau médias : une ligne vidéo, une ligne audio.</summary>
    [JsonIgnore]
    public string InfoLines
    {
        get
        {
            var v = Streams.Where(s => s.Kind == TrackKind.Video).Select(s => s.Summary).ToList();
            var a = Streams.Where(s => s.Kind == TrackKind.Audio).Select(s => s.Summary).ToList();
            var lines = new List<string>();
            if (v.Count > 0) lines.Add("Vidéo : " + string.Join(" · ", v));
            if (a.Count > 0) lines.Add("Audio : " + string.Join(" · ", a));
            var st = Streams.Where(s => s.Kind == TrackKind.Subtitle).Select(s => s.Summary).ToList();
            if (st.Count > 0) lines.Add("Sous-titres : " + string.Join(" · ", st));
            return string.Join("\n", lines);
        }
    }

    /// <summary>Texte d'état du proxy affiché dans le panneau médias (renseigné par l'application).</summary>
    [JsonIgnore] public string ProxyInfo { get; set; } = "";
    [JsonIgnore] public string FileName => System.IO.Path.GetFileName(Path);
    /// <summary>Vrai si le fichier a été déplacé ou supprimé.</summary>
    [JsonIgnore] public bool Missing => !System.IO.File.Exists(Path);
    public StreamInfo? Stream(int index) => Streams.FirstOrDefault(s => s.Index == index);
    public StreamInfo? FirstVideo => Streams.FirstOrDefault(s => s.Kind == TrackKind.Video);
}

public sealed class Clip
{
    public string Id { get; set; } = MediaSource.NewId();
    /// <summary>Les clips partageant le même GroupId sont liés (déplacés/coupés/supprimés ensemble).</summary>
    public string GroupId { get; set; } = MediaSource.NewId();
    public string SourceId { get; set; } = "";
    public int StreamIndex { get; set; }
    /// <summary>Point d'entrée dans la source (secondes).</summary>
    public double SourceIn { get; set; }
    /// <summary>Position sur la timeline (secondes).</summary>
    public double TimelineStart { get; set; }
    /// <summary>Durée du clip sur la timeline (secondes). Avec une vitesse ≠ 1, elle diffère de la durée de la partie de source utilisée.</summary>
    public double Length { get; set; }
    /// <summary>Vitesse de lecture (1 = normale, 2 = accéléré ×2, 0,5 = ralenti). Exige la recompression à l'export.</summary>
    public double Speed { get; set; } = 1.0;
    public double GainDb { get; set; }
    public string Name { get; set; } = "";

    // Placement dans l'image finale (clips vidéo, appliqué à l'export avec recompression).
    /// <summary>Centre du clip, en fraction de la largeur de l'image (0,5 = centré).</summary>
    public double PosX { get; set; } = 0.5;
    /// <summary>Centre du clip, en fraction de la hauteur de l'image (0,5 = centré).</summary>
    public double PosY { get; set; } = 0.5;
    /// <summary>Taille relative : 1 = la vidéo remplit l'image (rapport d'aspect conservé).</summary>
    public double Scale { get; set; } = 1.0;

    [JsonIgnore]
    public bool HasTransform => Math.Abs(PosX - 0.5) > 1e-4 || Math.Abs(PosY - 0.5) > 1e-4 || Math.Abs(Scale - 1.0) > 1e-4;

    [JsonIgnore] public double End => TimelineStart + Length;
    [JsonIgnore] public double SourceLength => Length * Speed;
    [JsonIgnore] public double SourceOut => SourceIn + Length * Speed;
    [JsonIgnore] public bool HasSpeed => Math.Abs(Speed - 1.0) > 1e-4;
    /// <summary>Temps de la source affiché à l'instant <paramref name="t"/> de la timeline.</summary>
    public double SrcAt(double t) => SourceIn + (t - TimelineStart) * Speed;
    /// <summary>Instant de la timeline où apparaît le temps <paramref name="s"/> de la source.</summary>
    public double TlAt(double s) => TimelineStart + (s - SourceIn) / Speed;

    public Clip Copy() => (Clip)MemberwiseClone();
}

public sealed class Track
{
    public string Id { get; set; } = MediaSource.NewId();
    public TrackKind Kind { get; set; }
    public string Name { get; set; } = "";
    public string Language { get; set; } = "";
    public bool Muted { get; set; }
    public List<Clip> Clips { get; set; } = new();

    public void Sort() => Clips.Sort((a, b) => a.TimelineStart.CompareTo(b.TimelineStart));
}

public sealed class Project
{
    public int FormatVersion { get; set; } = 1;
    public string Name { get; set; } = "Sans titre";
    /// <summary>Mode de travail : vrai = export avec recompression (x265), qui autorise la composition et le redimensionnement des pistes vidéo.</summary>
    public bool Recompress { get; set; }
    /// <summary>Cadence du projet (0 = celle de la première vidéo). Sert à la grille de la timeline, à l'aperçu et à l'export x265.</summary>
    public double Fps { get; set; }
    /// <summary>Zone de travail vidéo (0 = la plus grande vidéo). Sert au retour écran et à l'export x265.</summary>
    public int Width { get; set; }
    public int Height { get; set; }
    /// <summary>Réglages de performance (proxys, cache, mémoire) : sauvegardés avec le projet, hors annuler/rétablir.</summary>
    public PerfSettings Perf { get; set; } = new();
    public List<MediaSource> Sources { get; set; } = new();
    public List<Track> Tracks { get; set; } = new();

    [JsonIgnore]
    public double Duration => Tracks.SelectMany(t => t.Clips).Select(c => c.End).DefaultIfEmpty(0).Max();

    public MediaSource? Source(string id) => Sources.FirstOrDefault(s => s.Id == id);
    public IEnumerable<Clip> AllClips => Tracks.SelectMany(t => t.Clips);
    public Clip? FindClip(string id) => AllClips.FirstOrDefault(c => c.Id == id);
    public Track? TrackOf(Clip clip) => Tracks.FirstOrDefault(t => t.Clips.Contains(clip));

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static Project FromJson(string json) => JsonSerializer.Deserialize<Project>(json, Json) ?? new Project();

    public Project Clone() => FromJson(ToJson());

    public void CopyFrom(Project other)
    {
        Name = other.Name;
        Recompress = other.Recompress;
        Fps = other.Fps;
        Width = other.Width;
        Height = other.Height;
        Sources = other.Sources;
        Tracks = other.Tracks;
    }
}
