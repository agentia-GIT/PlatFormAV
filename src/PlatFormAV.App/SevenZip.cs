using SharpCompress.Archives.SevenZip;
using PlatFormAV.Core.Tools;

namespace PlatFormAV.App;

/// <summary>Extraction des archives .7z (FFMS2) sans programme externe, avec contrôle des chemins.</summary>
public static class SevenZip
{
    public static Task ExtractAsync(string archive, string dest, CancellationToken ct) => Task.Run(() =>
    {
        Directory.CreateDirectory(dest);
        using var a = SevenZipArchive.Open(archive);
        foreach (var e in a.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (e.IsDirectory || string.IsNullOrEmpty(e.Key)) continue;
            var target = ExtraToolsInstaller.SafeCombine(dest, e.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var src = e.OpenEntryStream();
            using var dst = File.Create(target);
            src.CopyTo(dst);
        }
    }, ct);
}
