using System.Security.Cryptography;
using System.Text;
using PlatFormAV.Core.Media;
using PlatFormAV.Core.Models;

namespace PlatFormAV.Core.Perf;

/// <summary>Index des images clés conservé sur disque (clé : chemin + taille + date + flux), pour ne pas le recalculer à chaque lancement.</summary>
public static class KeyframeDisk
{
    public static string DefaultDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlatFormAV", "keyframes");

    private static string FileFor(string dir, MediaSource s, int stream)
    {
        var fi = new FileInfo(s.Path);
        var key = $"{s.Path.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{stream}|{s.StartTime:0.######}";
        return Path.Combine(dir, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..24].ToLowerInvariant() + ".kfi");
    }

    public static KeyframeIndex? TryLoad(string dir, MediaSource s, int stream)
    {
        try
        {
            if (!File.Exists(s.Path)) return null;
            var f = FileFor(dir, s, stream);
            if (!File.Exists(f)) return null;
            using var br = new BinaryReader(File.OpenRead(f));
            if (br.ReadInt32() != 0x3149464B) return null;
            var n = br.ReadInt32();
            if (n < 0 || n > 50_000_000) return null;
            var list = new List<(double, double)>(n);
            for (var i = 0; i < n; i++) list.Add((br.ReadDouble(), br.ReadDouble()));
            return new KeyframeIndex(list);
        }
        catch { return null; }
    }

    public static void Save(string dir, MediaSource s, int stream, KeyframeIndex idx)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var f = FileFor(dir, s, stream);
            var tmp = f + ".tmp";
            using (var bw = new BinaryWriter(File.Create(tmp)))
            {
                bw.Write(0x3149464B);
                bw.Write(idx.Times.Length);
                for (var i = 0; i < idx.Times.Length; i++) { bw.Write(idx.Times[i]); bw.Write(idx.Dts[i]); }
            }
            File.Move(tmp, f, true);
        }
        catch { /* cache facultatif */ }
    }

    public static long Purge(string dir)
    {
        long n = 0;
        try
        {
            if (!Directory.Exists(dir)) return 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*.kfi")) { n += new FileInfo(f).Length; File.Delete(f); }
        }
        catch { }
        return n;
    }
}
