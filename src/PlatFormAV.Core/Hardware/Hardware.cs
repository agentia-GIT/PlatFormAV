using System.Globalization;
using System.Text.RegularExpressions;
using PlatFormAV.Core.Media;

namespace PlatFormAV.Core.Hardware;

public enum VideoEncoder { Auto, X265Cpu, Nvenc, Amf, Qsv }

public sealed class GpuInfo
{
    public string Name { get; set; } = "";
    public string Vendor { get; set; } = "";
    public long VramMb { get; set; }
    public string Driver { get; set; } = "";

    /// <summary>NVENC récent (Turing ou plus) : AQ temporelle, B-frames HEVC, etc.</summary>
    public bool IsNvidiaTuringOrNewer =>
        Vendor == "NVIDIA" && Regex.IsMatch(Name, @"RTX|GTX\s*16|\bA\d{3,4}\b|\bT4\b|\bL4\b|\bL40|Quadro\s+T|Quadro\s+RTX", RegexOptions.IgnoreCase);

    public override string ToString() =>
        $"{Name}" + (VramMb > 0 ? $" ({VramMb / 1024.0:0.#} Go)" : "") + (Driver.Length > 0 ? $" – pilote {Driver}" : "");
}

public sealed class EncoderSupport
{
    public bool Available { get; set; }
    public bool TenBit { get; set; }
}

public sealed class HardwareProfile
{
    public string CpuName { get; set; } = "";
    public int LogicalCores { get; set; } = Environment.ProcessorCount;
    public long TotalRamMb { get; set; }
    public List<GpuInfo> Gpus { get; set; } = new();
    public Dictionary<VideoEncoder, EncoderSupport> Encoders { get; set; } = new();
    public List<string> HwAccels { get; set; } = new();

    public GpuInfo? PrimaryGpu =>
        Gpus.OrderByDescending(g => g.Vendor == "NVIDIA" ? 3 : g.Vendor == "AMD" ? 2 : g.Vendor == "Intel" ? 1 : 0)
            .ThenByDescending(g => g.VramMb).FirstOrDefault();

    public bool Has(VideoEncoder e) => Encoders.TryGetValue(e, out var s) && s.Available;
    public bool HasTenBit(VideoEncoder e) => e == VideoEncoder.X265Cpu || (Encoders.TryGetValue(e, out var s) && s.Available && s.TenBit);

    /// <summary>Meilleur encodeur matériel HEVC disponible, ou null.</summary>
    public VideoEncoder? BestGpuEncoder()
    {
        foreach (var e in new[] { VideoEncoder.Nvenc, VideoEncoder.Qsv, VideoEncoder.Amf })
            if (Has(e)) return e;
        return null;
    }
}

public static class HardwareProbe
{
    public static async Task<HardwareProfile> DetectAsync(FfTools? ff, CancellationToken ct = default)
    {
        var hw = new HardwareProfile
        {
            LogicalCores = Environment.ProcessorCount,
            TotalRamMb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024),
            CpuName = ReadCpuName(),
        };

        await DetectGpusAsync(hw, ct).ConfigureAwait(false);

        hw.Encoders[VideoEncoder.X265Cpu] = new EncoderSupport { Available = true, TenBit = true };
        if (ff != null)
        {
            hw.HwAccels = await ListHwAccelsAsync(ff, ct).ConfigureAwait(false);
            var vendors = hw.Gpus.Select(g => g.Vendor).ToHashSet();
            bool unknown = vendors.Count == 0;
            if (unknown || vendors.Contains("NVIDIA")) hw.Encoders[VideoEncoder.Nvenc] = await TestEncoderAsync(ff, "hevc_nvenc", ct).ConfigureAwait(false);
            if (unknown || vendors.Contains("Intel")) hw.Encoders[VideoEncoder.Qsv] = await TestEncoderAsync(ff, "hevc_qsv", ct).ConfigureAwait(false);
            if (unknown || vendors.Contains("AMD")) hw.Encoders[VideoEncoder.Amf] = await TestEncoderAsync(ff, "hevc_amf", ct).ConfigureAwait(false);
        }
        return hw;
    }

    private static string ReadCpuName()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                var n = k?.GetValue("ProcessorNameString") as string;
                if (!string.IsNullOrWhiteSpace(n)) return Regex.Replace(n.Trim(), @"\s+", " ");
            }
            else if (File.Exists("/proc/cpuinfo"))
            {
                foreach (var line in File.ReadLines("/proc/cpuinfo"))
                    if (line.StartsWith("model name", StringComparison.OrdinalIgnoreCase))
                        return line[(line.IndexOf(':') + 1)..].Trim();
            }
        }
        catch { }
        return "CPU";
    }

    private static string VendorOf(string name)
    {
        if (Regex.IsMatch(name, "nvidia|geforce|quadro|rtx|tesla", RegexOptions.IgnoreCase)) return "NVIDIA";
        if (Regex.IsMatch(name, "amd|radeon|ati ", RegexOptions.IgnoreCase)) return "AMD";
        if (Regex.IsMatch(name, "intel|arc|uhd|iris", RegexOptions.IgnoreCase)) return "Intel";
        return "Autre";
    }

    private static async Task DetectGpusAsync(HardwareProfile hw, CancellationToken ct)
    {
        // NVIDIA : nvidia-smi donne la VRAM exacte.
        try
        {
            var r = await ProcessRunner.RunAsync("nvidia-smi",
                new[] { "--query-gpu=name,memory.total,driver_version", "--format=csv,noheader,nounits" }, ct).ConfigureAwait(false);
            if (r.ExitCode == 0)
            {
                foreach (var line in r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var p = line.Split(',').Select(s => s.Trim()).ToArray();
                    if (p.Length < 2) continue;
                    long.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb);
                    hw.Gpus.Add(new GpuInfo { Name = p[0], Vendor = "NVIDIA", VramMb = mb, Driver = p.Length > 2 ? p[2] : "" });
                }
            }
        }
        catch { /* pas de nvidia-smi */ }

        // Windows : adaptateurs d'affichage via le registre (AMD, Intel, et NVIDIA si nvidia-smi absent).
        try
        {
            if (!OperatingSystem.IsWindows()) return;
            using var cls = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls == null) return;
            foreach (var name in cls.GetSubKeyNames())
            {
                if (!Regex.IsMatch(name, @"^\d{4}$")) continue;
                using var k = cls.OpenSubKey(name);
                var desc = k?.GetValue("DriverDesc") as string;
                if (string.IsNullOrWhiteSpace(desc)) continue;
                if (Regex.IsMatch(desc, "basic|remote|virtual|microsoft", RegexOptions.IgnoreCase)) continue;
                var vendor = VendorOf(desc);
                if (hw.Gpus.Any(g => g.Vendor == vendor && vendor == "NVIDIA")) continue;
                long vram = 0;
                var q = k!.GetValue("HardwareInformation.qwMemorySize");
                if (q is long l) vram = l / (1024 * 1024);
                else if (k.GetValue("HardwareInformation.MemorySize") is byte[] b && b.Length >= 4)
                    vram = BitConverter.ToUInt32(b, 0) / (1024 * 1024);
                if (hw.Gpus.Any(g => g.Name == desc)) continue;
                hw.Gpus.Add(new GpuInfo { Name = desc, Vendor = vendor, VramMb = vram, Driver = k.GetValue("DriverVersion") as string ?? "" });
            }
        }
        catch { }
    }

    private static async Task<List<string>> ListHwAccelsAsync(FfTools ff, CancellationToken ct)
    {
        try
        {
            var r = await ProcessRunner.RunAsync(ff.FfmpegPath, new[] { "-hide_banner", "-hwaccels" }, ct).ConfigureAwait(false);
            return r.StdOut.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.EndsWith(':')).ToList();
        }
        catch { return new List<string>(); }
    }

    /// <summary>Teste réellement l'encodeur (le pilote/matériel peut manquer même si ffmpeg le liste).</summary>
    private static async Task<EncoderSupport> TestEncoderAsync(FfTools ff, string encoder, CancellationToken ct)
    {
        async Task<bool> Try(string pix)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(25));
                var r = await ProcessRunner.RunAsync(ff.FfmpegPath, new[]
                {
                    "-hide_banner", "-v", "error", "-f", "lavfi", "-i", "color=c=black:s=640x360:d=0.3:r=25",
                    "-vf", $"format={pix}", "-c:v", encoder, "-frames:v", "5", "-f", "null", "-",
                }, cts.Token).ConfigureAwait(false);
                return r.ExitCode == 0;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
            catch (OperationCanceledException) { throw; }
            catch { return false; }
        }

        var ok8 = await Try("nv12").ConfigureAwait(false);
        var ok10 = ok8 && await Try("p010le").ConfigureAwait(false);
        return new EncoderSupport { Available = ok8, TenBit = ok10 };
    }
}
