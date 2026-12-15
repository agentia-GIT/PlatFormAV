using System.Text.Json.Serialization;

namespace PlatFormAV.Core.Perf;

/// <summary>Un proxy (copie légère 540p) d'une source, enregistré dans le fichier projet.</summary>
public sealed class ProxyEntry
{
    public string SourceId { get; set; } = "";
    /// <summary>Nom du fichier proxy dans le dossier des proxys (le dossier peut changer : on ne stocke que le nom).</summary>
    public string FileName { get; set; } = "";
    public int Height { get; set; } = 540;
    /// <summary>« intra » (instantané, image par image) ou « light » (GOP court, plus léger).</summary>
    public string Mode { get; set; } = "intra";
    /// <summary>Taille et date du fichier source au moment de la création : sert à invalider le proxy si la source change.</summary>
    public long SrcSize { get; set; }
    public long SrcMtimeTicks { get; set; }
    /// <summary>start_time du proxy (peut différer de la source de quelques centièmes de seconde).</summary>
    public double Start { get; set; }
}

/// <summary>Réglages de performance, sauvegardés dans le fichier du projet.</summary>
public sealed class PerfSettings
{
    public bool ProxyEnabled { get; set; }
    public string ProxyMode { get; set; } = "compact";
    public int ProxyHeight { get; set; } = 360;
    /// <summary>Dossier des proxys. Vide tant que l'utilisateur ne l'a pas choisi.</summary>
    public string ProxyDir { get; set; } = "";
    public bool ProxyDirConfirmed { get; set; }
    /// <summary>Crée automatiquement le proxy de chaque source importée (sinon : à la demande).</summary>
    public bool ProxyAuto { get; set; }
    public int ProxyJobs { get; set; } = 1;
    public int ReserveCores { get; set; } = 2;

    /// <summary>Cache d'images en mémoire (Mo).</summary>
    public int FrameCacheMb { get; set; } = 256;
    public int MaxPreviewJobs { get; set; } = 2;
    /// <summary>Décodage matériel pour l'aperçu : « auto » ou « none ».</summary>
    public string PreviewHwDecode { get; set; } = "auto";
    public int PreviewHeight { get; set; } = 360;
    /// <summary>Décodeur de l'aperçu des originaux : « auto » (FFMS2 s'il est installé) ou « ffmpeg ».</summary>
    public string PreviewDecoder { get; set; } = "auto";
    public int UndoDepth { get; set; } = 100;
    /// <summary>Plafond du dossier de proxys / cache disque (Go).</summary>
    public int CacheMaxGb { get; set; } = 20;
    /// <summary>Dossier temporaire supplémentaire (vide = celui des paramètres de l'application).</summary>
    public string TempDir { get; set; } = "";
    /// <summary>Dernier niveau de charge proposé à l'utilisateur (évite de reproposer en boucle).</summary>
    public int LastAdvisedLevel { get; set; }

    public List<ProxyEntry> Proxies { get; set; } = new();

    [JsonIgnore]
    public ProxyEntry? this[string sourceId] => Proxies.FirstOrDefault(p => p.SourceId == sourceId);

    public PerfSettings Clone() => new()
    {
        ProxyEnabled = ProxyEnabled, ProxyMode = ProxyMode, ProxyHeight = ProxyHeight, ProxyDir = ProxyDir,
        ProxyDirConfirmed = ProxyDirConfirmed, ProxyAuto = ProxyAuto, ProxyJobs = ProxyJobs, ReserveCores = ReserveCores,
        FrameCacheMb = FrameCacheMb, MaxPreviewJobs = MaxPreviewJobs, PreviewHwDecode = PreviewHwDecode, PreviewDecoder = PreviewDecoder,
        PreviewHeight = PreviewHeight, UndoDepth = UndoDepth, CacheMaxGb = CacheMaxGb, TempDir = TempDir,
        LastAdvisedLevel = LastAdvisedLevel,
        Proxies = Proxies.Select(p => new ProxyEntry
        {
            SourceId = p.SourceId, FileName = p.FileName, Height = p.Height, Mode = p.Mode,
            SrcSize = p.SrcSize, SrcMtimeTicks = p.SrcMtimeTicks, Start = p.Start,
        }).ToList(),
    };
}
