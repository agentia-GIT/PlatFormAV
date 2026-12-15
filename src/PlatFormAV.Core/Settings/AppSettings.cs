using System.Text.Json;
using System.Text.Json.Serialization;
using PlatFormAV.Core.Hardware;

namespace PlatFormAV.Core.Settings;

public enum ContainerFormat { Mkv, Mp4 }
public enum RateMode { MatchSource, Crf }
public enum OptimizationProfile { Quality, Balanced, Speed }

public sealed class AppSettings
{
    // ── Matériel ───────────────────────────────────────────────
    public OptimizationProfile Profile { get; set; } = OptimizationProfile.Balanced;
    public VideoEncoder Encoder { get; set; } = VideoEncoder.X265Cpu;
    /// <summary>0 = automatique.</summary>
    public int Threads { get; set; }
    public string X265Preset { get; set; } = "slow";
    /// <summary>none | auto | cuda | d3d11va | dxva2 | qsv</summary>
    public string HwDecode { get; set; } = "auto";
    /// <summary>Normal | BelowNormal | High</summary>
    public string ProcessPriority { get; set; } = "Normal";
    /// <summary>0 = valeur par défaut de l'encodeur.</summary>
    public int RcLookahead { get; set; }
    public int ThreadQueueSize { get; set; } = 512;
    public int MaxMuxingQueue { get; set; } = 1024;
    /// <summary>Au-delà de ce nombre de clips vidéo, le décodage matériel est coupé (une session de décodeur par clip).</summary>
    public int HwDecodeMaxInputs { get; set; } = 6;
    public string TempDir { get; set; } = "";

    // ── Export (valeurs par défaut) ────────────────────────────
    public ContainerFormat Container { get; set; } = ContainerFormat.Mkv;
    public RateMode RateMode { get; set; } = RateMode.MatchSource;
    /// <summary>Débit cible = débit de la source × ce facteur (≥ 1 pour ne jamais descendre sous la source).</summary>
    public double BitrateFactor { get; set; } = 1.10;
    public int Crf { get; set; } = 14;
    public bool TenBit { get; set; } = true;
    public bool TwoPass { get; set; } = true;
    public bool AudioCopyWhenPossible { get; set; } = true;
    /// <summary>auto | flac | aac | ac3 | eac3</summary>
    public string AudioCodec { get; set; } = "auto";

    // ── Mises à jour / chemins ─────────────────────────────────
    public bool AutoCheckUpdates { get; set; } = true;
    public string Repo { get; set; } = "agentia-GIT/PlatFormAV";
    /// <summary>Dossier ffmpeg personnalisé ("" = dossier codec à côté de l'exe).</summary>
    public string FfmpegDir { get; set; } = "";
    /// <summary>Langues de l'OCR (codes Tesseract séparés par des virgules) téléchargées à l'installation.</summary>
    public string OcrLanguages { get; set; } = "fra,eng";
    public string LastProjectDir { get; set; } = "";
    public string LastExportDir { get; set; } = "";
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Clone(AppSettings s) =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(s, Json), Json) ?? new AppSettings();

    public static string FilePath
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PlatFormAV");
            return Path.Combine(dir, "settings.json");
        }
    }

    public static AppSettings Load(string? path = null)
    {
        try
        {
            path ??= FilePath;
            if (File.Exists(path))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json) ?? new AppSettings();
        }
        catch { /* fichier corrompu : on repart sur les valeurs par défaut */ }
        return new AppSettings();
    }

    public static void Save(AppSettings s, string? path = null)
    {
        path ??= FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(s, Json));
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>Calcule des réglages adaptés à la machine (CPU, GPU, RAM).</summary>
public static class SettingsOptimizer
{
    public static AppSettings Apply(AppSettings s, HardwareProfile hw, OptimizationProfile profile)
    {
        s.Profile = profile;
        var cores = Math.Max(1, hw.LogicalCores);
        var ramGb = hw.TotalRamMb / 1024.0;
        var gpu = hw.BestGpuEncoder();

        // Encodeur : qualité max = x265 CPU ; équilibré/vitesse = GPU si présent.
        s.Encoder = profile switch
        {
            OptimizationProfile.Quality => VideoEncoder.X265Cpu,
            _ => gpu ?? VideoEncoder.X265Cpu,
        };

        // Threads : on laisse de la marge à l'interface en mode équilibré.
        s.Threads = profile == OptimizationProfile.Balanced && cores > 4 ? cores - 2 : cores;

        s.X265Preset = profile switch
        {
            OptimizationProfile.Quality => cores >= 16 && ramGb >= 16 ? "slower" : "slow",
            OptimizationProfile.Balanced => "medium",
            _ => "veryfast",
        };

        // Décodage matériel.
        var pg = hw.PrimaryGpu;
        s.HwDecode = pg?.Vendor switch
        {
            "NVIDIA" when hw.HwAccels.Contains("cuda") || hw.HwAccels.Count == 0 => "cuda",
            "Intel" or "AMD" when hw.HwAccels.Contains("d3d11va") => "d3d11va",
            _ => hw.HwAccels.Contains("d3d11va") ? "d3d11va" : "none",
        };
        // Chaque clip ouvre un décodeur : on borne selon la VRAM.
        var vramGb = (pg?.VramMb ?? 0) / 1024.0;
        s.HwDecodeMaxInputs = vramGb >= 12 ? 16 : vramGb >= 8 ? 10 : vramGb >= 4 ? 6 : 3;

        // RAM : files d'attente et lookahead.
        s.ThreadQueueSize = ramGb >= 32 ? 4096 : ramGb >= 16 ? 2048 : ramGb >= 8 ? 1024 : 512;
        s.MaxMuxingQueue = ramGb >= 16 ? 4096 : 1024;
        s.RcLookahead = profile == OptimizationProfile.Quality
            ? (ramGb >= 16 ? 60 : 40)
            : (profile == OptimizationProfile.Balanced ? 32 : 20);
        s.ProcessPriority = profile == OptimizationProfile.Balanced ? "BelowNormal" : "Normal";
        return s;
    }
}
