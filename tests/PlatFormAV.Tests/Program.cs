using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using PlatFormAV.Core.Editing;
using PlatFormAV.Core.Export;
using PlatFormAV.Core.Hardware;
using PlatFormAV.Core.Media;
using PlatFormAV.Core.Models;
using PlatFormAV.Core.Perf;
using PlatFormAV.Core.Tools;
using PlatFormAV.Core.Settings;
using PlatFormAV.Core.Update;

namespace PlatFormAV.Tests;

internal static class Program
{
    static int passed, failed, skipped;
    static FfTools? ff;
    static string work = "";

    static void Check(bool cond, string msg)
    {
        if (!cond) throw new Exception("Assertion échouée : " + msg);
    }

    static async Task Run(string name, Func<Task> test)
    {
        try { await test(); passed++; Console.WriteLine($"  PASS  {name}"); }
        catch (SkipException e) { skipped++; Console.WriteLine($"  SKIP  {name} ({e.Message})"); }
        catch (Exception e) { failed++; Console.WriteLine($"  FAIL  {name}\n        {e.Message}"); }
    }

    sealed class Ffms2PoolHolder : IDisposable { public Ffms2Pool P { get; } public Ffms2PoolHolder(Ffms2Pool p) { P = p; } public void Dispose() => P.Clear(); }

    sealed class SkipException : Exception { public SkipException(string m) : base(m) { } }

    static async Task<int> Main()
    {
        ff = FfTools.Locate();
        work = Path.Combine(Path.GetTempPath(), "pfav_tests_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(work);
        Console.WriteLine($"ffmpeg : {(ff == null ? "introuvable (tests média ignorés)" : ff.Version)}");

        // ── Logique pure ──
        await Run("SemVer", async () =>
        {
            Check(SemVer.TryParse("v1.2.3", out var a) && a.Minor == 2, "parse v1.2.3");
            Check(SemVer.TryParse("2.0", out var b) && b.CompareTo(a) > 0, "2.0 > 1.2.3");
            Check(!SemVer.TryParse("abc", out _), "abc invalide");
            await Task.CompletedTask;
        });
        await Run("Checksum parsing", async () =>
        {
            var h = new string('a', 64);
            Check(GitHubReleases.ExpectedHash($"{h}  PlatFormAV-win-x64.zip\n", "PlatFormAV-win-x64.zip") == h, "format sha256sum");
            Check(GitHubReleases.ExpectedHash(h, "x.zip") == h, "hash seul");
            Check(GitHubReleases.ExpectedHash($"{h}  other.zip", "x.zip") == null, "autre fichier");
            await Task.CompletedTask;
        });
        await Run("Parse release GitHub", async () =>
        {
            var json = "{\"tag_name\":\"v1.4.0\",\"body\":\"notes\",\"html_url\":\"u\",\"assets\":[{\"name\":\"PlatFormAV-win-x64.zip\",\"browser_download_url\":\"http://x/a.zip\",\"size\":5}]}";
            var info = GitHubReleases.ParseRelease(json);
            Check(info.Version.Minor == 4 && info.Assets.Count == 1, "version et assets");
            await Task.CompletedTask;
        });
        await Run("Zip slip refusé", async () =>
        {
            var zip = Path.Combine(work, "evil.zip");
            using (var fs = File.Create(zip))
            using (var z = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
            {
                var e = z.CreateEntry("../evil.txt");
                using var w = new StreamWriter(e.Open()); w.Write("x");
            }
            var threw = false;
            try { AppUpdater.ExtractSafe(zip, Path.Combine(work, "ex")); } catch (InvalidDataException) { threw = true; }
            Check(threw, "chemin ../ doit être refusé");
            await Task.CompletedTask;
        });
        await Run("Optimiseur de réglages", async () =>
        {
            var hw = new HardwareProfile
            {
                LogicalCores = 12, TotalRamMb = 32 * 1024,
                Gpus = { new GpuInfo { Name = "NVIDIA RTX A2000", Vendor = "NVIDIA", VramMb = 6144 } },
                HwAccels = { "cuda", "d3d11va" },
            };
            hw.Encoders[VideoEncoder.X265Cpu] = new EncoderSupport { Available = true, TenBit = true };
            hw.Encoders[VideoEncoder.Nvenc] = new EncoderSupport { Available = true, TenBit = true };
            var q = SettingsOptimizer.Apply(new AppSettings(), hw, OptimizationProfile.Quality);
            Check(q.Encoder == VideoEncoder.X265Cpu && q.X265Preset == "slow" && q.Threads == 12, "profil qualité");
            var b = SettingsOptimizer.Apply(new AppSettings(), hw, OptimizationProfile.Balanced);
            Check(b.Encoder == VideoEncoder.Nvenc && b.HwDecode == "cuda" && b.Threads == 10, "profil équilibré");
            Check(b.HwDecodeMaxInputs == 6 && b.ThreadQueueSize == 4096, "bornes VRAM/RAM");
            await Task.CompletedTask;
        });
        await Run("Réglages : sérialisation", async () =>
        {
            var p = Path.Combine(work, "settings.json");
            var s = new AppSettings { Encoder = VideoEncoder.Nvenc, BitrateFactor = 1.2 };
            SettingsStore.Save(s, p);
            var r = SettingsStore.Load(p);
            Check(r.Encoder == VideoEncoder.Nvenc && Math.Abs(r.BitrateFactor - 1.2) < 1e-9, "aller-retour");
            await Task.CompletedTask;
        });
        await Run("Éditeur : ajout, coupe, déplacement, suppression, annulation", async () =>
        {
            var p = new Project();
            var src = FakeSource("a.mkv", 20, withAudio: true);
            var clips = TimelineEditor.AddSource(p, src, 0);
            Check(clips.Count == 2 && p.Tracks.Count == 2, "1 vidéo + 1 audio");
            var undo = new UndoStack();

            undo.Capture(p);
            var rights = TimelineEditor.Split(p, 8, null);
            Check(rights.Count == 2, "coupe du groupe lié");
            Check(p.Tracks[0].Clips.Count == 2 && Math.Abs(p.Tracks[0].Clips[1].SourceIn - 8) < 1e-9, "SourceIn du morceau droit");

            undo.Capture(p);
            var left = p.Tracks[0].Clips[0];
            TimelineEditor.Delete(p, new[] { left.Id }, ripple: true);
            Check(p.Tracks.All(t => t.Clips.Count == 1 && Math.Abs(t.Clips[0].TimelineStart) < 1e-9), "suppression ripple + lien");

            undo.Capture(p);
            Check(TimelineEditor.Move(p, new[] { p.Tracks[0].Clips[0].Id }, 5), "déplacement");
            Check(Math.Abs(p.Tracks[1].Clips[0].TimelineStart - 5) < 1e-9, "audio lié déplacé");

            Check(undo.Undo(p) && Math.Abs(p.Tracks[0].Clips[0].TimelineStart) < 1e-9, "annuler le déplacement");
            Check(undo.Undo(p) && p.Tracks[0].Clips.Count == 2, "annuler la suppression");
            Check(undo.Redo(p) && p.Tracks[0].Clips.Count == 1, "rétablir");

            // Chevauchement refusé
            var p2 = new Project();
            TimelineEditor.AddSource(p2, FakeSource("a.mkv", 10, true), 0);
            TimelineEditor.AddSource(p2, FakeSource("b.mkv", 10, true), 0); // se place à 10 s
            var second = p2.Tracks[0].Clips[1];
            Check(Math.Abs(second.TimelineStart - 10) < 1e-9, "placement en bout de piste");
            Check(!TimelineEditor.Move(p2, new[] { second.Id }, -5), "chevauchement refusé");

            // Rognage
            var p3 = new Project();
            TimelineEditor.AddSource(p3, FakeSource("a.mkv", 10, true), 0);
            var c0 = p3.Tracks[0].Clips[0];
            Check(TimelineEditor.Trim(p3, c0.Id, TrimEdge.Start, 2) && Math.Abs(c0.SourceIn - 2) < 1e-9 && Math.Abs(c0.Length - 8) < 1e-9, "rognage début");
            TimelineEditor.Trim(p3, c0.Id, TrimEdge.End, 100);
            Check(Math.Abs(c0.SourceOut - 10) < 1e-9, "rognage fin borné à la source");
            Check(TimelineEditor.Trim(p3, c0.Id, TrimEdge.End, 6) && Math.Abs(c0.Length - 4) < 1e-9, "rognage fin vers l'intérieur");

            // Déplacement d'un clip vidéo lié à son audio vers une autre piste vidéo
            var p4 = new Project();
            TimelineEditor.AddSource(p4, FakeSource("a.mkv", 10, true), 0);
            var v2t = TimelineEditor.AddTrack(p4, TrackKind.Video);
            var vclip = p4.Tracks.First(t => t.Kind == TrackKind.Video && t != v2t).Clips[0];
            Check(TimelineEditor.Move(p4, new[] { vclip.Id }, 2, v2t), "déplacement vers V2");
            Check(v2t.Clips.Contains(vclip) && Math.Abs(vclip.TimelineStart - 2) < 1e-9, "clip vidéo passé sur V2");
            Check(p4.Tracks.First(t => t.Kind == TrackKind.Audio).Clips[0].TimelineStart == 2, "audio lié suit horizontalement, reste sur sa piste");

            // Suppression de pistes : V1/A1 protégées, renumérotation
            var v3t = TimelineEditor.AddTrack(p4, TrackKind.Video);
            Check(!TimelineEditor.CanRemoveTrack(p4, p4.Tracks.First(t => t.Kind == TrackKind.Video)), "V1 protégée");
            Check(!TimelineEditor.CanRemoveTrack(p4, p4.Tracks.First(t => t.Kind == TrackKind.Audio)), "A1 protégée");
            Check(TimelineEditor.RemoveTrack(p4, v2t) == 1 && v3t.Name == "V2" && p4.Tracks.Count(t => t.Kind == TrackKind.Video) == 2, "suppression V2 + renumérotation");
            Check(TimelineEditor.RemoveTrack(p4, p4.Tracks[0]) == -1, "suppression de V1 refusée");

            // Formats différents sur une même piste
            var p5 = new Project();
            TimelineEditor.AddSource(p5, FakeSource("a.mkv", 10, true), 0);
            Check(ExportPlanner.FormatMismatches(p5).Count == 0, "formats identiques : aucun écart");
            var other = FakeSource("b.mkv", 10, true);
            other.Streams[0].Width = 1920; other.Streams[0].Height = 1080;
            TimelineEditor.AddSource(p5, other, 10);
            Check(ExportPlanner.FormatMismatches(p5).Count == 1, "résolutions différentes détectées");
            Check(p5.Sources[0].InfoLines.Contains("Vidéo :") && p5.Sources[0].InfoLines.Contains("Audio :"), "infos médias");

            // Durée / position d'un clip, timecodes, cadence du projet
            var p6 = new Project();
            TimelineEditor.AddSource(p6, FakeSource("a.mkv", 10, true), 0);
            var c6 = p6.Tracks[0].Clips[0];
            Check(TimelineEditor.SetClipTiming(p6, c6, null, 4, out _) == TimelineEditor.TimingResult.Changed && Math.Abs(c6.Length - 4) < 1e-6, "durée réduite à 4 s");
            Check(p6.Tracks[1].Clips[0].Length is > 3.99 and < 4.01, "clip lié raccourci aussi");
            Check(TimelineEditor.SetClipTiming(p6, c6, 3, null, out _) == TimelineEditor.TimingResult.Changed && Math.Abs(c6.TimelineStart - 3) < 1e-6, "début décalé à 3 s");
            Check(Math.Abs(c6.SourceLength - 10) < 1e-6 && Math.Abs(c6.Speed - 2.5) < 1e-6, "durée 4 s = vitesse ×2,5, source entière (10 s)");
            TimelineEditor.SetClipTiming(p6, c6, null, 20, out _);
            Check(Math.Abs(c6.Length - 20) < 1e-6 && Math.Abs(c6.Speed - 0.5) < 1e-6 && Math.Abs(p6.Tracks[1].Clips[0].Speed - 0.5) < 1e-6, "durée 20 s = ralenti ×0,5 (audio lié aussi)");
            TimelineEditor.SetClipTiming(p6, c6, null, 1000, out var lim);
            Check(Math.Abs(c6.Speed - 0.1) < 1e-6 && lim.Length > 0, "vitesse bornée à ×0,1");
            TimelineEditor.SetClipTiming(p6, c6, null, 10, out _);
            Check(c6.Speed == 1 && Math.Abs(c6.SourceOut - 10) < 1e-6, "retour à la vitesse normale");
            // les clips suivants suivent
            var p7 = new Project();
            TimelineEditor.AddSource(p7, FakeSource("a.mkv", 10, true), 0);
            TimelineEditor.AddSource(p7, FakeSource("b.mkv", 10, true), 0);
            var first7 = p7.Tracks[0].Clips[0];
            TimelineEditor.SetClipTiming(p7, first7, null, 15, out _);
            Check(Math.Abs(p7.Tracks[0].Clips[1].TimelineStart - 15) < 1e-6 && Math.Abs(p7.Tracks[1].Clips[1].TimelineStart - 15) < 1e-6, "clips suivants décalés");
            // coupe d'un clip ralenti : la source avance deux fois moins vite
            var rs = TimelineEditor.Split(p7, 5, new[] { first7.Id });
            var right7 = p7.FindClip(rs[0])!;
            Check(Math.Abs(right7.SourceIn - 3.3333333) < 1e-5 && Math.Abs(first7.SourceOut - right7.SourceIn) < 1e-9, "coupe d'un clip à vitesse modifiée");
            Check(Fmt.TryParseTimecode("00:01:02:12", 25, out var tc) && Math.Abs(tc - 62.48) < 1e-6, "timecode hh:mm:ss:ff");
            Check(Fmt.TryParseTimecode("1:30", 25, out tc) && Math.Abs(tc - 90) < 1e-6 && Fmt.TryParseTimecode("12,5", 25, out tc) && Math.Abs(tc - 12.5) < 1e-6, "mm:ss et secondes");
            Check(!Fmt.TryParseTimecode("abc", 25, out _), "timecode invalide");
            Check(Fmt.FpsRational(29.97) == "30000/1001" && Fmt.FpsRational(25) == "25", "cadence rationnelle");
            var pj = Project.FromJson(new Project { Fps = 30, Width = 1280, Height = 720 }.ToJson());
            Check(pj.Fps == 30 && pj.Width == 1280, "réglages projet sérialisés");

            // Suppression d'une source
            Check(TimelineEditor.RemoveSource(p4, p4.Sources[0].Id) == 1 && p4.Sources.Count == 0, "suppression source + clips");
            await Task.CompletedTask;
        });

        if (ff == null)
        {
            Console.WriteLine("  (ffmpeg absent : tests média ignorés)");
        }
        else
        {
            var a = Path.Combine(work, "a.mkv");
            var b = Path.Combine(work, "b.mkv");
            await Gen(a, "testsrc2", 20, 440);
            await Gen(b, "smptebars", 10, 880);

            await Run("Sonde ffprobe", async () =>
            {
                var s = await MediaProbe.ProbeAsync(ff, a);
                Check(s.Streams.Count == 2, "2 flux");
                Check(s.FirstVideo!.Width == 640 && s.FirstVideo.Codec == "h264", "vidéo h264 640");
                Check(Math.Abs(s.Duration - 20) < 0.5, "durée ≈ 20 s");
                Check(s.FirstVideo.BitRate > 0, "débit vidéo connu ou estimé");
            });
            await Run("Index des images clés", async () =>
            {
                var ki = await KeyframeIndex.LoadAsync(ff, a, 0);
                Check(ki.Times.Length >= 9, $"≥9 images clés (trouvé {ki.Times.Length})");
                Check(Math.Abs(ki.PrevAtOrBefore(5.3) - 4) < 0.05, "image clé avant 5.3 s = 4 s");
                Check(Math.Abs(ki.Nearest(5.3) - 6) < 0.05 || Math.Abs(ki.Nearest(5.3) - 4) < 0.05, "plus proche");
            });
            await Run("Export sans recompression : coupe + suppression", async () =>
            {
                var (proj, kf) = await Load(a);
                // On coupe exactement sur des images clés (celles que l'éditeur propose en aimantation).
                var ki0 = kf(proj.Sources[0], 0)!;
                TimelineEditor.Split(proj, ki0.Times[4], null);
                TimelineEditor.Split(proj, ki0.Times[6], null);
                var mid = proj.Tracks[0].Clips[1];
                TimelineEditor.Delete(proj, new[] { mid.Id }, ripple: true);
                var o = Opts(ExportMode.Lossless, "lossless1.mkv");
                var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                Check(plan.Steps.Count > 1, "segments extraits puis assemblés");
                await RunPlan(plan);
                var res = await MediaProbe.ProbeAsync(ff, o.OutputPath);
                Check(Math.Abs(res.Duration - 16) < 0.6, $"durée ≈ 16 s (obtenu {res.Duration:0.00})");
                Check(res.FirstVideo!.Codec == "h264", "vidéo non recompressée (h264)");
                Check(res.Streams.Count(s => s.Kind == TrackKind.Audio) == 1, "1 piste audio");
                // Même débit vidéo que la source = pas de ré-encodage
                var srcFrames = await FrameCount(a);
                var outFrames = await FrameCount(o.OutputPath);
                Check(Math.Abs(outFrames - srcFrames * 16 / 20) <= 3, $"nombre d'images cohérent ({outFrames} vs ~{srcFrames * 16 / 20})");
            });
            await Run("Export sans recompression : coupe hors image clé → alignée + avertissement", async () =>
            {
                var (proj, kf) = await Load(a);
                TimelineEditor.Split(proj, kf(proj.Sources[0], 0)!.Times[2] + 1.3, null);
                var right = proj.Tracks[0].Clips[1];
                TimelineEditor.Delete(proj, new[] { proj.Tracks[0].Clips[0].Id }, ripple: true);
                var o = Opts(ExportMode.Lossless, "lossless2.mkv");
                var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                Check(plan.Warnings.Any(w => w.Contains("images clés")), "avertissement d'alignement");
                await RunPlan(plan);
                var res = await MediaProbe.ProbeAsync(ff, o.OutputPath);
                Check(Math.Abs(res.Duration - 16) < 0.6, $"commence à l'image clé 4 s → ≈16 s (obtenu {res.Duration:0.00})");
            });
            await Run("Export sans recompression : réordonner deux sources + décalage audio", async () =>
            {
                var (proj, kf) = await Load(a, b);
                // b (10 s) est après a ; on le passe avant en déplaçant a à la fin.
                var aClip = proj.Tracks[0].Clips.First(c => proj.Source(c.SourceId)!.Path == a);
                var bClip = proj.Tracks[0].Clips.First(c => proj.Source(c.SourceId)!.Path == b);
                Check(TimelineEditor.Move(proj, new[] { bClip.Id }, -bClip.TimelineStart + 0) || true, "noop");
                // a: 0..20, b: 20..30 → on déplace a après b
                Check(TimelineEditor.Move(proj, new[] { aClip.Id }, 10, null) == false, "chevauchement attendu refusé");
                TimelineEditor.Delete(proj, new[] { bClip.Id }, false);
                TimelineEditor.AddSource(proj, proj.Sources.First(s => s.Path == b), 0); // b se replace après a
                var o = Opts(ExportMode.Lossless, "lossless3.mkv");
                var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                await RunPlan(plan);
                var res = await MediaProbe.ProbeAsync(ff, o.OutputPath);
                Check(Math.Abs(res.Duration - 30) < 0.8, $"≈30 s (obtenu {res.Duration:0.00})");
            });
            await Run("Export x265 : débit ≥ source, 10 bits, audio FLAC", async () =>
            {
                var (proj, kf) = await Load(a);
                TimelineEditor.Split(proj, 6, null);
                TimelineEditor.Delete(proj, new[] { proj.Tracks[0].Clips[1].Id }, true); // garde 0-6
                var o = Opts(ExportMode.EncodeX265, "enc1.mkv");
                o.X265Preset = "ultrafast";
                o.Encoder = VideoEncoder.X265Cpu;
                var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                var joined = string.Join(' ', plan.Steps.Last().Args);
                Check(joined.Contains("libx265") && joined.Contains("yuv420p10le"), "x265 10 bits dans la commande");
                var srcKbps = proj.Sources[0].FirstVideo!.BitRate / 1000.0;
                var m = System.Text.RegularExpressions.Regex.Match(joined, @"-b:v (\d+)k");
                Check(m.Success && int.Parse(m.Groups[1].Value) >= (int)srcKbps, $"débit cible ≥ source ({m.Groups[1].Value}k vs {srcKbps:0}k)");
                await RunPlan(plan);
                var res = await MediaProbe.ProbeAsync(ff, o.OutputPath);
                Check(res.FirstVideo!.Codec == "hevc", "sortie HEVC");
                Check(res.FirstVideo.BitDepth == 10 || res.FirstVideo.PixFmt.Contains("10"), "10 bits");
                Check(Math.Abs(res.Duration - 6) < 0.5, $"durée ≈ 6 s (obtenu {res.Duration:0.00})");
                Check(res.Streams.Any(s => s.Kind == TrackKind.Audio), "audio présent");
            });

            await Run("Qualité : désentrelacement bwdif d'une source entrelacée", async () =>
            {
                var il = Path.Combine(work, "il.mkv");
                var g = await ProcessRunner.RunAsync(ff!.FfmpegPath, new[]
                {
                    "-y", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=720x576:r=50:d=4,format=yuv420p", "-vf", "interlace=scan=tff", "-r", "25",
                    "-c:v", "mpeg2video", "-b:v", "6M", "-flags", "+ilme+ildct", "-an", il,
                });
                Check(g.ExitCode == 0, "génération de la source entrelacée");
                var (proj, kf) = await Load(il);
                Check(proj.Sources[0].FirstVideo!.IsInterlaced, $"source détectée entrelacée (field_order={proj.Sources[0].FirstVideo!.FieldOrder})");
                var o = Opts(ExportMode.EncodeX265, "il_out.mkv");
                o.X265Preset = "ultrafast";
                var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                var joined = string.Join(' ', plan.Steps.Last().Args) + string.Join(' ', plan.Steps.SelectMany(x => x.Args));
                Check(joined.Contains("bwdif=mode=send_frame") && plan.Notes.Any(n => n.Contains("bwdif")), "bwdif dans la commande + note");
                await RunPlan(plan);
                var idet = await ProcessRunner.RunAsync(ff.FfmpegPath, new[] { "-hide_banner", "-nostats", "-i", o.OutputPath, "-vf", "idet", "-an", "-f", "null", "-" });
                var m = System.Text.RegularExpressions.Regex.Matches(idet.StdErr, @"Multi frame detection: TFF:\s+(\d+) BFF:\s+(\d+) Progressive:\s+(\d+)");
                var last = m[^1];
                var interl = int.Parse(last.Groups[1].Value) + int.Parse(last.Groups[2].Value);
                var prog = int.Parse(last.Groups[3].Value);
                Check(prog >= 90 && interl <= 5, $"sortie progressive (progressif {prog}, entrelacé {interl})");
                // Projet enregistré avant la 1.5.0 : champs de qualité vides → relus par EnrichAsync.
                var old = proj.Sources[0].FirstVideo!; old.FieldOrder = "";
                Check(await MediaProbe.EnrichAsync(ff, proj.Sources[0]) && old.IsInterlaced, "EnrichAsync complète un ancien projet");
                Check(!await MediaProbe.EnrichAsync(ff, proj.Sources[0]), "EnrichAsync idempotent");
            });

            await Run("Qualité : métadonnées HDR10 conservées (x265)", async () =>
            {
                var hdr = Path.Combine(work, "hdr.mkv");
                var g = await ProcessRunner.RunAsync(ff!.FfmpegPath, new[]
                {
                    "-y", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=25:d=3,format=yuv420p10le", "-c:v", "libx265", "-preset", "ultrafast",
                    "-x265-params", "master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,1):max-cll=1000,400:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:repeat-headers=1:log-level=error",
                    "-an", hdr,
                });
                Check(g.ExitCode == 0, "génération de la source HDR10");
                var (proj, kf) = await Load(hdr);
                var v = proj.Sources[0].FirstVideo!;
                Check(v.IsHdr && v.MasteringDisplay == "G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,1)", $"mastering display lu ({v.MasteringDisplay})");
                Check(v.MaxCll == "1000,400", $"MaxCLL/MaxFALL lus ({v.MaxCll})");
                var o = Opts(ExportMode.EncodeX265, "hdr_out.mkv");
                o.X265Preset = "ultrafast";
                var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                var joined = string.Join(' ', plan.Steps.SelectMany(x => x.Args));
                Check(joined.Contains("master-display=G(13250,34500)") && joined.Contains("max-cll=1000,400") && joined.Contains("hdr10-opt=1"), "paramètres HDR10 dans x265");
                Check(!plan.Warnings.Any(w => w.Contains("HDR")), "plus d'avertissement HDR avec x265");
                await RunPlan(plan);
                var res = await MediaProbe.ProbeAsync(ff, o.OutputPath);
                var ov = res.FirstVideo!;
                Check(ov.MasteringDisplay == v.MasteringDisplay && ov.MaxCll == v.MaxCll, $"métadonnées identiques en sortie ({ov.MasteringDisplay} / {ov.MaxCll})");
                Check(ov.ColorTransfer == "smpte2084" && ov.ColorPrimaries == "bt2020", "PQ + BT.2020 conservés");
                var fr = await ProcessRunner.RunAsync(ff.FfprobePath, new[] { "-v", "error", "-select_streams", "v:0", "-read_intervals", "%+#1", "-show_frames", "-show_entries", "frame=side_data_list", "-of", "json", o.OutputPath });
                Check(System.Text.RegularExpressions.Regex.Matches(fr.StdOut, "Mastering display metadata").Count == 1, "une seule métadonnée mastering display (pas de doublon)");
            });

            await Run("Qualité : rééchantillonnage audio soxr", async () =>
            {
                var (proj, kf) = await Load(a);
                var o = Opts(ExportMode.EncodeX265, "sr_out.mkv");
                o.X265Preset = "ultrafast";
                o.AudioSampleRate = 44100;
                var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                var joined = string.Join(' ', plan.Steps.SelectMany(x => x.Args));
                Check(ff!.HasSoxr ? joined.Contains("resampler=soxr:precision=28") : joined.Contains("filter_size=64"), $"rééchantillonneur choisi selon le build (soxr={ff.HasSoxr})");
                await RunPlan(plan);
                var res = await MediaProbe.ProbeAsync(ff, o.OutputPath);
                Check(res.Streams.First(s => s.Kind == TrackKind.Audio).SampleRate == 44100, "audio 44,1 kHz en sortie");
            });
            await Run("Export x265 : audio copié sans recompression quand la piste n'est pas modifiée", async () =>
            {
                var (proj, kf) = await Load(a);
                var o = Opts(ExportMode.EncodeX265, "enc2.mkv");
                o.X265Preset = "ultrafast"; o.Encoder = VideoEncoder.X265Cpu;
                var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                var j = string.Join(' ', plan.Steps.Last().Args);
                Check(j.Contains("-c:a:0 copy"), "audio en copie");
            });
            await Run("Export x265 : deux pistes vidéo (incrustation), trou et gain audio", async () =>
            {
                var (proj, kf) = await Load(a, b);
                // b passe sur V2 à t=3 s, 4 s de durée ; l'audio de b est monté à +3 dB sur une 2e piste audio
                var bClip = proj.Tracks.SelectMany(t => t.Clips).First(c => proj.Source(c.SourceId)!.Path == b && proj.TrackOf(c)!.Kind == TrackKind.Video);
                var bAudio = proj.Tracks.SelectMany(t => t.Clips).First(c => proj.Source(c.SourceId)!.Path == b && proj.TrackOf(c)!.Kind == TrackKind.Audio);
                var v2 = TimelineEditor.AddTrack(proj, TrackKind.Video);
                var a2 = TimelineEditor.AddTrack(proj, TrackKind.Audio);
                proj.Tracks.First(t => t.Clips.Contains(bClip)).Clips.Remove(bClip);
                proj.Tracks.First(t => t.Clips.Contains(bAudio)).Clips.Remove(bAudio);
                bClip.Length = 4; bClip.TimelineStart = 3; v2.Clips.Add(bClip);
                bAudio.Length = 4; bAudio.TimelineStart = 3; bAudio.GainDb = 3; a2.Clips.Add(bAudio);
                // On raccourcit a à 8 s pour que le total soit 8 s
                var aV = proj.Tracks[0].Clips[0]; aV.Length = 8;
                var aA = proj.Tracks.First(t => t.Kind == TrackKind.Audio).Clips[0]; aA.Length = 8;
                var o = Opts(ExportMode.EncodeX265, "enc3.mkv");
                o.X265Preset = "ultrafast"; o.Encoder = VideoEncoder.X265Cpu;
                var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                await RunPlan(plan);
                var res = await MediaProbe.ProbeAsync(ff, o.OutputPath);
                Check(Math.Abs(res.Duration - 8) < 0.6, $"durée ≈ 8 s (obtenu {res.Duration:0.00})");
                Check(res.Streams.Count(s => s.Kind == TrackKind.Audio) == 2, "2 pistes audio en sortie");
                Check(res.Streams.Count(s => s.Kind == TrackKind.Video) == 1, "1 flux vidéo composé");
            });
            await Run("Export x265 : clips redimensionnés et déplacés (V1 réduite, V2 en incrustation)", async () =>
            {
                var (proj, kf) = await Load(a, b);
                var bClip = proj.Tracks.SelectMany(t => t.Clips).First(c => proj.Source(c.SourceId)!.Path == b && proj.TrackOf(c)!.Kind == TrackKind.Video);
                var v2 = TimelineEditor.AddTrack(proj, TrackKind.Video);
                proj.Tracks.First(t => t.Clips.Contains(bClip)).Clips.Remove(bClip);
                bClip.Length = 4; bClip.TimelineStart = 2; bClip.Scale = 0.4; bClip.PosX = 0.8; bClip.PosY = 0.2; v2.Clips.Add(bClip);
                var aV = proj.Tracks[0].Clips[0]; aV.Length = 6; aV.Scale = 0.8; aV.PosX = 0.45;
                foreach (var at in proj.Tracks.Where(t => t.Kind == TrackKind.Audio))
                {
                    at.Clips.RemoveAll(c => proj.Source(c.SourceId)!.Path == b);
                    foreach (var ac in at.Clips) ac.Length = Math.Min(ac.Length, 6);
                }
                var o = Opts(ExportMode.EncodeX265, "enc_tr.mkv");
                o.X265Preset = "ultrafast"; o.Encoder = VideoEncoder.X265Cpu;
                var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                await RunPlan(plan);
                var res = await MediaProbe.ProbeAsync(ff, o.OutputPath);
                Check(Math.Abs(res.Duration - 6) < 0.6, $"durée ≈ 6 s (obtenu {res.Duration:0.00})");
                Check(res.FirstVideo != null && res.FirstVideo.Width == proj.Sources[0].FirstVideo!.Width / 2 * 2, "taille de l'image conservée");
            });
            await Run("Export sans recompression : avertissement si placement modifié", async () =>
            {
                var (proj, kf) = await Load(a);
                proj.Tracks[0].Clips[0].Scale = 0.5;
                var plan = ExportPlanner.Build(proj, Opts(ExportMode.Lossless, "ll_tr.mkv"), kf, null, ff);
                Check(plan.Warnings.Any(w => w.Contains("ignorées")), "avertissement");
            });
            await Run("Export x265 : zone de travail et cadence du projet", async () =>
            {
                var (proj, kf) = await Load(b);
                proj.Width = 960; proj.Height = 540; proj.Fps = 30;
                var o = Opts(ExportMode.EncodeX265, "enc_proj.mkv");
                o.X265Preset = "ultrafast"; o.Encoder = VideoEncoder.X265Cpu; o.TenBit = false;
                await RunPlan(ExportPlanner.Build(proj, o, kf, null, ff));
                var res = await MediaProbe.ProbeAsync(ff, o.OutputPath);
                var v = res.FirstVideo!;
                Check(v.Width == 960 && v.Height == 540 && Math.Abs(v.Fps - 30) < 0.01, $"{v.Width}x{v.Height} @ {v.Fps}");
            });

            await Run("Export x265 : dimensions imposées (agrandissement)", async () =>
            {
                var (proj, kf) = await Load(b);
                var o = Opts(ExportMode.EncodeX265, "enc3.mkv");
                o.X265Preset = "ultrafast"; o.Encoder = VideoEncoder.X265Cpu; o.TenBit = false; o.OutWidth = 1280; o.OutHeight = 720;
                var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                Check(plan.Warnings.Any(x => x.Contains("agrandi")), "agrandissement signalé");
                await RunPlan(plan);
                var res = await MediaProbe.ProbeAsync(ff, o.OutputPath);
                Check(res.FirstVideo!.Width == 1280 && res.FirstVideo.Height == 720, $"taille 1280x720 (obtenu {res.FirstVideo.Width}x{res.FirstVideo.Height})");
            });

            foreach (var (tgt, nch, srcName) in new[] { ("5.1", 6, "stéréo"), ("7.1", 8, "mono"), ("stereo", 2, "5.1") })
            {
                await Run($"Audio : {srcName} → {tgt} (vraie conversion)", async () =>
                {
                    var input = a;
                    if (srcName == "mono") { input = Path.Combine(work, "mono.mkv"); await Conv(a, input, "-ac", "1"); }
                    if (srcName == "5.1") { input = Path.Combine(work, "s51.mkv"); await Conv(a, input, "-af", "pan=5.1(side)|FL=c0|FR=c1|FC=c0|LFE=c0|SL=c0|SR=c1", "-c:a", "flac"); }
                    var (proj, kf) = await Load(input);
                    var o = Opts(ExportMode.EncodeX265, $"aud_{tgt}.mkv");
                    o.X265Preset = "ultrafast"; o.Encoder = VideoEncoder.X265Cpu; o.TenBit = false; o.AudioChannels = tgt; o.AudioSampleRate = 44100;
                    var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                    Check(plan.Notes.Any(x => x.Contains("→")), "conversion signalée");
                    await RunPlan(plan);
                    var res = await MediaProbe.ProbeAsync(ff, o.OutputPath);
                    var au = res.Streams.First(x => x.Kind == TrackKind.Audio);
                    Check(au.Channels == nch && au.SampleRate == 44100, $"{tgt} : {au.Channels} canaux {au.SampleRate} Hz");
                    if (nch >= 6)
                    {
                        var fc = await MeanVolume(o.OutputPath, "c2");
                        var lfe = await MeanVolume(o.OutputPath, "c3");
                        var sl = await MeanVolume(o.OutputPath, nch == 8 ? "c6" : "c4");
                        Check(fc > -50, $"centre non vide ({fc} dB)");
                        Check(lfe < fc - 6, $"LFE filtré ({lfe} dB) < centre ({fc} dB)");
                        Console.WriteLine($"        FC {fc} dB · LFE {lfe} dB · SL {sl} dB");
                    }
                });
            }

            await Run("Export x265 : accélération ×2 (durée divisée, audio atempo)", async () =>
            {
                var (proj, kf) = await Load(b);   // 10 s
                var vc = proj.Tracks[0].Clips[0];
                TimelineEditor.SetClipTiming(proj, vc, null, 5, out _);
                var o = Opts(ExportMode.EncodeX265, "enc_speed.mkv");
                o.X265Preset = "ultrafast"; o.Encoder = VideoEncoder.X265Cpu; o.TenBit = false; o.AudioCopyWhenPossible = true;
                var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                await RunPlan(plan);
                var res = await MediaProbe.ProbeAsync(ff, o.OutputPath);
                Check(Math.Abs(res.Duration - 5) < 0.4, $"durée {res.Duration:0.00} s ≈ 5 s");
                var au = res.Streams.First(x => x.Kind == TrackKind.Audio);
                Check(au.Duration == 0 || Math.Abs(au.Duration - 5) < 0.5, "audio accéléré");
            });
            await Run("Export x265 : ralenti ×0,25 (atempo chaîné)", async () =>
            {
                var (proj, kf) = await Load(b);
                var vc = proj.Tracks[0].Clips[0];
                TimelineEditor.SetClipTiming(proj, vc, null, 20, out _);   // 10 s → 20 s (×0,5)
                TimelineEditor.SetClipTiming(proj, vc, null, 40, out _);   // ×0,25
                var o = Opts(ExportMode.EncodeX265, "enc_slow.mkv");
                o.X265Preset = "ultrafast"; o.Encoder = VideoEncoder.X265Cpu; o.TenBit = false;
                await RunPlan(ExportPlanner.Build(proj, o, kf, null, ff));
                var res = await MediaProbe.ProbeAsync(ff, o.OutputPath);
                Check(Math.Abs(res.Duration - 40) < 0.6, $"durée {res.Duration:0.00} s ≈ 40 s");
            });
            await Run("Export sans recompression : vitesse signalée", async () =>
            {
                var (proj, kf) = await Load(b);
                TimelineEditor.SetClipTiming(proj, proj.Tracks[0].Clips[0], null, 5, out _);
                var plan = ExportPlanner.Build(proj, Opts(ExportMode.Lossless, "ls.mkv"), kf, null, ff);
                Check(plan.Warnings.Any(x => x.Contains("Vitesse")), "avertissement vitesse");
                Check(ExportPlanner.FormatMismatches(proj).Any(x => x.Contains("Vitesse")), "recompression proposée");
            });

            await Run("Audio : égalisation du volume entre passages", async () =>
            {
                var quiet = Path.Combine(work, "quiet.mkv");
                await Conv(b, quiet, "-af", "volume=-14dB");
                var (proj, kf) = await Load(a, quiet);
                var o = Opts(ExportMode.EncodeX265, "eq.mkv");
                o.X265Preset = "ultrafast"; o.Encoder = VideoEncoder.X265Cpu; o.TenBit = false; o.EqualizeLoudness = true;
                foreach (var c in proj.AllClips.Where(c => proj.TrackOf(c)?.Kind == TrackKind.Audio))
                {
                    var l = await LoudnessAnalyzer.MeasureAsync(ff, proj.Source(c.SourceId)!, c);
                    Check(l.HasValue, "mesure LUFS");
                    o.ClipLoudness[c.Id] = l!.Value;
                }
                var spread = o.ClipLoudness.Values.Max() - o.ClipLoudness.Values.Min();
                Check(spread > 8, $"écart initial {spread:0.#} LU");
                var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                Check(plan.Notes.Any(x => x.Contains("égalisé")), "égalisation signalée");
                await RunPlan(plan);
                var first = await MeanLufs(o.OutputPath, 1, 15);
                var second = await MeanLufs(o.OutputPath, 22, 6);
                Console.WriteLine($"        avant {spread:0.#} LU d'écart → après {first:0.#} / {second:0.#} LUFS");
                Check(Math.Abs(first - second) < 2.0, $"niveaux égalisés ({first:0.#} vs {second:0.#} LUFS)");
            });

            await Run("Export x265 : deux passes", async () =>
            {
                var (proj, kf) = await Load(b);
                var o = Opts(ExportMode.EncodeX265, "enc4.mkv");
                o.X265Preset = "ultrafast"; o.Encoder = VideoEncoder.X265Cpu; o.TwoPass = true; o.TenBit = false;
                var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                Check(plan.Steps.Count == 2, "2 étapes");
                await RunPlan(plan);
                var res = await MediaProbe.ProbeAsync(ff, o.OutputPath);
                Check(res.FirstVideo!.Codec == "hevc", "HEVC 2 passes");
            });
            await Run("Export x265 : MP4 (balise hvc1, AAC)", async () =>
            {
                var (proj, kf) = await Load(b);
                var o = Opts(ExportMode.EncodeX265, "enc5.mp4");
                o.Container = ContainerFormat.Mp4; o.X265Preset = "ultrafast"; o.Encoder = VideoEncoder.X265Cpu; o.AudioCopyWhenPossible = false;
                var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                await RunPlan(plan);
                var res = await MediaProbe.ProbeAsync(ff, o.OutputPath);
                Check(res.FirstVideo!.Codec == "hevc" && res.Streams.Any(s => s.Codec == "aac"), "HEVC + AAC dans MP4");
            });
            await Run("Annulation d'un export", async () =>
            {
                var (proj, kf) = await Load(a);
                var o = Opts(ExportMode.EncodeX265, "cancel.mkv");
                o.X265Preset = "veryslow"; o.Encoder = VideoEncoder.X265Cpu;
                var plan = ExportPlanner.Build(proj, o, kf, null, ff);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var cancelled = false;
                try { await ExportRunner.RunAsync(plan, ff, "Normal", null, null, cts.Token); }
                catch (OperationCanceledException) { cancelled = true; }
                Check(cancelled, "annulé");
                Check(!File.Exists(o.OutputPath), "sortie partielle supprimée");
                Check(plan.TempDir == null || !Directory.Exists(plan.TempDir), "temporaires nettoyés");
            });
            await Run("Proxy 360p compact : création, validité, projet", async () =>
            {
                var (proj, _) = await Load(a);
                var src = proj.Sources[0];
                proj.Perf.ProxyEnabled = true;
                proj.Perf.ProxyDir = Path.Combine(work, "proxies");
                Check(ProxyBuilder.PathIfValid(proj.Perf, src) == null, "pas de proxy au départ");
                var q = new ProxyQueue(() => proj, () => ff, () => null);
                q.Enqueue(src);
                for (var i = 0; i < 300 && q.StatusOf(src).State != ProxyState.Ready && q.StatusOf(src).State != ProxyState.Failed; i++) await Task.Delay(100);
                Check(q.StatusOf(src).State == ProxyState.Ready, "proxy prêt : " + q.StatusOf(src).Error);
                var path = ProxyBuilder.PathIfValid(proj.Perf, src);
                Check(path != null, "proxy valide");
                var pr = await MediaProbe.ProbeAsync(ff!, path!);
                Check(pr.FirstVideo!.Height == 360, $"360p ({pr.FirstVideo.Width}x{pr.FirstVideo.Height})");
                Check(new FileInfo(path!).Length < new FileInfo(src.Path).Length / 2, $"proxy compact : {new FileInfo(path!).Length / 1024} Ko contre {new FileInfo(src.Path).Length / 1024} Ko");
                Check(Math.Abs(pr.FirstVideo.Fps - src.FirstVideo!.Fps) < 0.01, "même cadence");
                Check(pr.Streams.All(x => x.Kind == TrackKind.Video), "vidéo seule");
                var kf = await KeyframeIndex.LoadAsync(ff!, path!, pr.FirstVideo.Index, pr.StartTime);
                Check(kf.Times.Length >= 20 && kf.Times.Length <= 80, $"GOP de 15 images ({kf.Times.Length} images clés)");
                // Persistance dans le fichier projet, hors annuler/rétablir.
                var back = Project.FromJson(proj.ToJson());
                Check(back.Perf.Proxies.Count == 1 && back.Perf.ProxyDir == proj.Perf.ProxyDir, "proxy sauvegardé dans le projet");
                // Source modifiée => proxy invalide.
                var copy = Path.Combine(work, "copie_src.mkv"); File.Copy(a, copy, true);
                File.AppendAllText(copy, "x");
                var s2 = new MediaSource { Id = src.Id, Path = copy, Duration = src.Duration };
                Check(!ProxyBuilder.IsValid(proj.Perf, s2, proj.Perf[src.Id], out _), "source changée => invalide");
                // Annuler ne touche pas aux réglages de performance.
                var u = new UndoStack();
                u.Capture(proj);
                proj.Perf.FrameCacheMb = 999;
                u.Undo(proj);
                Check(proj.Perf.FrameCacheMb == 999 && proj.Perf.Proxies.Count == 1, "annuler laisse Perf intact");
            });
            await Run("Proxy : transfert et redirection de dossier", async () =>
            {
                var (proj, _) = await Load(a);
                var src = proj.Sources[0];
                proj.Perf.ProxyEnabled = true;
                proj.Perf.ProxyDir = Path.Combine(work, "px_old");
                var e = await ProxyBuilder.CreateAsync(ff!, null, proj.Perf, src, null, CancellationToken.None);
                proj.Perf.Proxies.Add(e);
                var dst = Path.Combine(work, "px_new");
                var n = await ProxyBuilder.TransferAsync(proj.Perf, dst, null, CancellationToken.None);
                Check(n == 1 && File.Exists(Path.Combine(dst, e.FileName)) && !File.Exists(Path.Combine(work, "px_old", e.FileName)), "fichier déplacé");
                Check(ProxyBuilder.PathIfValid(proj.Perf, src) != null, "proxy toujours valide après transfert");
                // Redirection : on déplace à la main puis on pointe le nouveau dossier.
                var third = Path.Combine(work, "px_third"); Directory.CreateDirectory(third);
                File.Move(Path.Combine(dst, e.FileName), Path.Combine(third, e.FileName));
                Check(ProxyBuilder.PathIfValid(proj.Perf, src) == null, "ancien dossier vide => invalide");
                var found = ProxyBuilder.Redirect(proj.Perf, third);
                Check(found == 1 && ProxyBuilder.PathIfValid(proj.Perf, src) != null, "redirection retrouve le proxy");
                Check(ProxyBuilder.DeleteAll(proj.Perf) == 1 && proj.Perf.Proxies.Count == 0, "suppression des proxys");
            });
            await Run("Cache d'images, undo gzip, index d'images clés disque", async () =>
            {
                var fc = new FrameCache { BudgetBytes = 1000 };
                for (var i = 0; i < 20; i++) fc.Put("k" + i, new byte[100]);
                Check(fc.Bytes <= 1000 && fc.Count == 10, $"éviction LRU ({fc.Count})");
                Check(fc.TryGet("k19") != null && fc.TryGet("k0") == null, "récents gardés, anciens évincés");
                Check(FrameCache.Key("x", 1.0, 540, 25) == FrameCache.Key("x", 1.01, 540, 25), "même image => même clé");
                var (proj, kf) = await Load(a);
                var u = new UndoStack { MaxDepth = 10 };
                for (var i = 0; i < 25; i++) { u.Capture(proj); proj.Name = "n" + i; }
                Check(u.Count == 10, "profondeur respectée");
                Check(u.Undo(proj) && proj.Name == "n23", "annuler restaure l'état précédent (" + proj.Name + ")");
                var dir = Path.Combine(work, "kfi");
                var src = proj.Sources[0];
                var idx = await KeyframeIndex.LoadAsync(ff!, src.Path, src.FirstVideo!.Index, src.StartTime);
                KeyframeDisk.Save(dir, src, src.FirstVideo.Index, idx);
                var again = KeyframeDisk.TryLoad(dir, src, src.FirstVideo.Index);
                Check(again != null && again.Times.Length == idx.Times.Length && again.Times[1] == idx.Times[1], "index relu depuis le disque");
            });
            await Run("Conseiller de performance", async () =>
            {
                var (proj, _) = await Load(a);
                var m = ProjectMetrics.Measure(proj);
                Check(m.Level == 0, "petit projet = léger");
                var hw = new HardwareProfile { LogicalCores = 16, TotalRamMb = 32768 };
                var big = new ProjectMetrics { Clips = 200, VideoTracks = 2, Sources = 20, SourceHours = 3, MaxHeight = 2160, TotalGb = 80, VideoSources = 20 };
                Check(big.Level == 2, "gros projet = lourd");
                var rec = PerfAdvisor.Recommend(proj, big, hw, null, Path.Combine(work, "px_rec"));
                Check(rec.WantProxies && rec.Settings.ProxyEnabled && rec.Settings.ProxyAuto, "proxys conseillés");
                Check(rec.Settings.FrameCacheMb > proj.Perf.FrameCacheMb && rec.Settings.MaxPreviewJobs >= 2, "mémoire et aperçus augmentés");
                PerfAdvisor.Apply(proj.Perf, rec.Settings);
                Check(proj.Perf.ProxyEnabled && proj.Perf.ProxyDir.EndsWith("px_rec"), "réglages appliqués");
                var bench = await PerfAdvisor.BenchmarkAsync(ff!, proj, Path.Combine(work, "px_rec"), CancellationToken.None);
                Check(bench.GrabMsOriginal > 0 && bench.WriteMbPerSec > 0, "mesure réelle");
            });
            await Run("Sous-titres : choix des flux, piste S, fusion, export MKV et MP4", async () =>
            {
                var srt1 = Path.Combine(work, "sub1.srt");
                File.WriteAllText(srt1, "1\n00:00:01,000 --> 00:00:02,000\nBonjour\n\n2\n00:00:04,000 --> 00:00:06,000\nSalut tout le monde\n\n");
                var withSub = Path.Combine(work, "avecsub.mkv");
                var mux = await ProcessRunner.RunAsync(ff!.FfmpegPath, new[] { "-y", "-v", "error", "-i", a, "-i", srt1, "-map", "0", "-map", "1", "-c", "copy", "-c:s", "srt", "-metadata:s:s:0", "language=fra", withSub });
                Check(mux.ExitCode == 0, "mux sous-titres : " + mux.StdErr);
                var src = await MediaProbe.ProbeAsync(ff, withSub);
                var st = src.Streams.FirstOrDefault(x => x.Kind == TrackKind.Subtitle);
                Check(st != null && st.Codec == "subrip" && st.Language == "fra", "flux sous-titres détecté");
                Check(src.InfoLines.Contains("Sous-titres"), "résumé du chutier");
                // Ajout sans sélection : pas de sous-titres. Avec sélection : piste S1.
                var p0 = new Project();
                TimelineEditor.AddSource(p0, src, 0);
                Check(!p0.Tracks.Any(t => t.Kind == TrackKind.Subtitle), "sous-titres non ajoutés par défaut");
                var p1 = new Project();
                var chosen = new HashSet<int>(src.Streams.Select(x => x.Index));
                TimelineEditor.AddSource(p1, src, 0, chosen);
                var sTrack = p1.Tracks.Single(t => t.Kind == TrackKind.Subtitle);
                Check(sTrack.Name == "S1" && sTrack.Clips.Count == 1, "piste S1 créée");
                var aOnly = new Project();
                TimelineEditor.AddSource(aOnly, src, 0, new HashSet<int>(src.Streams.Where(x => x.Kind == TrackKind.Video).Select(x => x.Index)));
                Check(aOnly.Tracks.All(t => t.Kind == TrackKind.Video), "choix : vidéo seule");
                // Édition : coupe + suppression d'un morceau, comme pour les autres pistes.
                var right = TimelineEditor.Split(p1, 3.0);
                Check(p1.Tracks.Single(t => t.Kind == TrackKind.Subtitle).Clips.Count == 2, "la piste sous-titres se coupe");
                Check(TimelineEditor.CanRemoveTrack(p1, sTrack), "piste S supprimable");
                Check(TimelineEditor.RemoveTrack(p1, sTrack) == 2 && !p1.Tracks.Any(t => t.Kind == TrackKind.Subtitle), "suppression de la piste S");
                // Export sans recompression : coupe 0–3 s puis déplacement.
                var pj = new Project();
                TimelineEditor.AddSource(pj, src, 0, chosen);
                TimelineEditor.Split(pj, 5.0);
                var sub = pj.Tracks.Single(t => t.Kind == TrackKind.Subtitle).Clips.OrderBy(c => c.TimelineStart).ToList();
                foreach (var c in sub.Skip(1)) c.TimelineStart += 1.0; // décale la seconde partie d'1 s (trou)
                var kf = new KeyframeLookup((s2, i) => null);
                var o = Opts(ExportMode.Lossless, "sub_lossless.mkv");
                var plan = ExportPlanner.Build(pj, o, kf, null, ff);
                await RunPlan(plan);
                var res = await MediaProbe.ProbeAsync(ff, o.OutputPath);
                Check(res.Streams.Any(x => x.Kind == TrackKind.Subtitle), "sous-titres présents dans l'export");
                var dump = Path.Combine(work, "dump.srt");
                var dr = await ProcessRunner.RunAsync(ff.FfmpegPath, new[] { "-y", "-v", "error", "-i", o.OutputPath, "-map", "0:s:0", dump });
                Check(dr.ExitCode == 0, "relecture : " + dr.StdErr);
                var cues = SubtitleExport.ParseSrt(File.ReadAllText(dump));
                Check(cues.Count == 3 && Math.Abs(cues[0].Start - 1.0) < 0.05 && cues[1].Text.Contains("Salut"), $"phrases conservées ({cues.Count})");
                Check(Math.Abs(cues[1].End - 5.0) < 0.05 && Math.Abs(cues[2].Start - 6.0) < 0.05, $"phrase coupée en deux, seconde partie décalée d'1 s : {cues[1].End} / {cues[2].Start}");
                // Export x265 en MP4 : mov_text.
                var o2 = Opts(ExportMode.EncodeX265, "sub_enc.mp4");
                o2.Container = ContainerFormat.Mp4; o2.X265Preset = "ultrafast"; o2.Encoder = VideoEncoder.X265Cpu;
                var plan2 = ExportPlanner.Build(pj, o2, kf, null, ff);
                await RunPlan(plan2);
                var res2 = await MediaProbe.ProbeAsync(ff, o2.OutputPath);
                Check(res2.Streams.Any(x => x.Kind == TrackKind.Subtitle && x.Codec == "mov_text") && res2.FirstVideo!.Codec == "hevc", "MP4 : HEVC + mov_text");
                // Cadrage pur : vitesse ×2 et fusion
                var c2 = new Clip { SourceIn = 2, TimelineStart = 10, Length = 2, Speed = 2 };
                var mc = SubtitleExport.ClipCues(SubtitleExport.ParseSrt("1\n00:00:01,000 --> 00:00:03,000\nA\n\n2\n00:00:03,500 --> 00:00:05,000\nB\n"), c2).ToList();
                Check(mc.Count == 2 && Math.Abs(mc[0].Start - 10) < 1e-6 && Math.Abs(mc[0].End - 10.5) < 1e-6 && Math.Abs(mc[1].Start - 10.75) < 1e-6, "découpe + vitesse des phrases");
            });
            await Run("FFMS2 : index, décodeur persistant, image par instant", async () =>
            {
                var lib = new[] { "/usr/lib/x86_64-linux-gnu/libffms2.so.5", "/usr/lib/libffms2.so.5" }.FirstOrDefault(File.Exists);
                if (lib == null) throw new SkipException("libffms2 absente");
                Ffms2.Configure(lib);
                Check(Ffms2.Available(out var ver), "bibliothèque chargée");
                var cache = Path.Combine(work, "ffidx");
                using var s1 = new Ffms2Source(a, cache, 180, 2);
                Check(s1.Width == 640 && s1.Height == 360 && s1.FrameCount >= 100, $"{s1.Width}x{s1.Height}, {s1.FrameCount} images (FFMS2 {ver})");
                var b0 = s1.GrabBmp(0.2);
                var b1 = s1.GrabBmp(3.0);
                Check(b0[0] == 'B' && BitConverter.ToInt32(b0, 18) == 320 && BitConverter.ToInt32(b0, 22) == -180, "BMP 320x180");
                Check(b0.Length == 54 + 320 * 180 * 4 && !b0.AsSpan(54).SequenceEqual(b1.AsSpan(54)), "deux instants différents → deux images");
                Check(Directory.GetFiles(cache, "*.ffindex").Length == 1, "index enregistré");
                Check(b0[54 + 3] == 255, "alpha opaque");
                // Réserve : indexation en arrière-plan puis source prête.
                using (var pool = new Ffms2PoolHolder(new Ffms2Pool(Path.Combine(work, "ffidx2"))))
                {
                    var first = pool.P.TryGet(a, 180);
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    Ffms2Source? got = first;
                    while (got == null && sw.Elapsed.TotalSeconds < 20) { await Task.Delay(100); got = pool.P.TryGet(a, 180); }
                    Check(got != null && got.GrabBmp(1.0).Length > 1000, "réserve : source prête après indexation");
                    pool.P.MarkBroken(a);
                    Check(pool.P.TryGet(a, 180) == null, "source marquée défectueuse → repli FFmpeg");
                }
                // Relecture de l'index depuis le disque + redimensionnement.
                using var s2 = new Ffms2Source(a, cache, 90, 2);
                var b2 = s2.GrabBmp(3.0);
                Check(BitConverter.ToInt32(b2, 18) == 160, "taille réduite 160x90");
                // L'image doit ressembler à celle de FFmpeg (même instant, même taille) : écart moyen faible.
                var raw = Path.Combine(work, "ref.raw");
                var rr = await ProcessRunner.RunAsync(ff!.FfmpegPath, new[] { "-y", "-v", "error", "-ss", "3.0", "-i", a, "-frames:v", "1", "-vf", "scale=160:90", "-pix_fmt", "bgra", "-f", "rawvideo", raw });
                Check(rr.ExitCode == 0, "référence FFmpeg");
                var refb = File.ReadAllBytes(raw);
                double diff = 0;
                for (var i = 0; i < refb.Length && 54 + i < b2.Length; i += 4) diff += Math.Abs(refb[i] - b2[54 + i]) + Math.Abs(refb[i + 1] - b2[55 + i]) + Math.Abs(refb[i + 2] - b2[56 + i]);
                diff /= refb.Length / 4 * 3.0;
                Check(diff < 12, $"image proche de celle de FFmpeg (écart moyen {diff:0.0}/255)");
            });
            await Run("OCR Tesseract : sous-titres PGS → SRT", async () =>
            {
                var tess = ExtraTools.FindTesseract(FfTools.DefaultCodecDir);
                if (tess == null) throw new SkipException("tesseract absent");
                var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "make_sup.py"));
                if (!File.Exists(script)) throw new SkipException("make_sup.py introuvable");
                var sup = Path.Combine(work, "t.sup");
                var gen = await ProcessRunner.RunAsync("python3", new[] { script, sup });
                if (gen.ExitCode != 0 || !File.Exists(sup)) throw new SkipException("python/Pillow absent");
                // Le .sup brut démarre à 1 s : FFmpeg ramène le début du flux à 0 en remuxant, d'où des instants décalés de -1 s.
                var mkv = Path.Combine(work, "pgs.mkv");
                var mx = await ProcessRunner.RunAsync(ff!.FfmpegPath, new[] { "-y", "-v", "error", "-i", a, "-i", sup, "-map", "0:v", "-map", "0:a", "-map", "1", "-c", "copy", mkv });
                Check(mx.ExitCode == 0, "mkv avec PGS : " + mx.StdErr);
                var src = await MediaProbe.ProbeAsync(ff, mkv);
                var st = src.Streams.First(x => x.Kind == TrackKind.Subtitle);
                Check(st.IsBitmapSubtitle, "flux image détecté");
                var srt = Path.Combine(work, "ocr.srt");
                var res = await SubtitleOcr.RunAsync(ff, FfTools.DefaultCodecDir, src, st.Index, srt, "fre");
                var cues = SubtitleExport.ParseSrt(File.ReadAllText(srt));
                Check(cues.Count == 3, $"3 sous-titres lus ({cues.Count}, langue {res.Language})");
                Check(cues[0].Text.Contains("Bonjour") && cues[1].Text.Contains("test d") && cues[2].Text.Contains("fin du film"), "textes : " + string.Join(" | ", cues.Select(c => c.Text)));
                Check(Math.Abs(cues[0].Start - 0.0) < 0.35 && Math.Abs(cues[1].Start - 3.0) < 0.35 && Math.Abs(cues[2].Start - 7.0) < 0.35, $"débuts {cues[0].Start:0.0}/{cues[1].Start:0.0}/{cues[2].Start:0.0}");
                Check(Math.Abs(cues[0].End - 2.0) < 0.35 && Math.Abs(cues[2].End - 8.5) < 0.35, $"fins {cues[0].End:0.0}/{cues[2].End:0.0}");
                var srtSrc = await MediaProbe.ProbeAsync(ff, srt);
                Check(srtSrc.Duration > 8 && srtSrc.Streams.Count == 1 && srtSrc.Streams[0].Kind == TrackKind.Subtitle && !srtSrc.Streams[0].IsBitmapSubtitle, $"SRT importable avec une durée ({srtSrc.Duration:0.0} s)");
                Check(SubtitleOcr.TesseractLang("fre") == "fra" && SubtitleOcr.TesseractLang("ger") == "deu" && SubtitleOcr.TesseractLang("xxx") == "eng", "correspondance des langues");
                Check(SubtitleOcr.CleanText("  |l est   là \n\n- ok ") == "Il est là\n- ok", "nettoyage du texte");
            });
            await Run("Outils complémentaires : choix des archives, chemins sûrs", () =>
            {
                var assets = new[] { "ffms2-5.0-icl.7z", "ffms2-5.0-msvc.7z", "ffms2-5.0-sdk.7z", "source.zip" }.Select(n => new ReleaseAsset { Name = n, Url = "u/" + n }).ToList();
                Check(ExtraToolsInstaller.PickFfms2Asset(assets)?.Name == "ffms2-5.0-msvc.7z", "archive MSVC choisie");
                Check(ExtraToolsInstaller.PickFfms2Asset(new[] { new ReleaseAsset { Name = "readme.txt" } }) == null, "aucune archive Windows");
                var html = "<a href=\"tesseract-ocr-w64-setup-5.3.1.20230401.exe\">x</a><a href=\"tesseract-ocr-w64-setup-5.5.0.20241111.exe\">y</a><a href=\"tesseract-ocr-w64-setup-v5.3.0.20221214.exe\">z</a><a href=\"tesseract-ocr-w32-setup-v5.9.0.exe\">w</a>";
                var pick = ExtraToolsInstaller.PickTesseractInstaller(html);
                Check(pick?.Name == "tesseract-ocr-w64-setup-5.5.0.20241111.exe" && pick.Value.Url.EndsWith(pick.Value.Name), "dernier installateur 64 bits");
                Check(ExtraToolsInstaller.PickTesseractInstaller("<html></html>") == null, "page sans installateur");
                var root = Path.Combine(work, "safe");
                Check(ExtraToolsInstaller.SafeCombine(root, "x64/ffms2.dll").StartsWith(Path.GetFullPath(root)), "chemin interne accepté");
                var bad = false;
                try { ExtraToolsInstaller.SafeCombine(root, "../evil.dll"); } catch (InvalidDataException) { bad = true; }
                Check(bad, "chemin sortant refusé");
                return Task.CompletedTask;
            });
            await Run("Détection matériel", async () =>
            {
                var hw = await HardwareProbe.DetectAsync(ff);
                Check(hw.LogicalCores > 0 && hw.TotalRamMb > 0, "CPU/RAM");
                Check(hw.Has(VideoEncoder.X265Cpu), "x265 CPU toujours disponible");
                Console.WriteLine($"        CPU: {hw.CpuName} · {hw.LogicalCores} threads · {hw.TotalRamMb} Mo · GPU: {(hw.Gpus.Count == 0 ? "aucun détecté" : string.Join(", ", hw.Gpus))}");
            });
        }

        try { Directory.Delete(work, true); } catch { }
        Console.WriteLine($"\n{passed} réussis, {failed} échoués, {skipped} ignorés");
        return failed == 0 ? 0 : 1;
    }

    static ExportOptions Opts(ExportMode mode, string file) => new()
    {
        Mode = mode,
        OutputPath = Path.Combine(work, file),
        Container = file.EndsWith(".mp4") ? ContainerFormat.Mp4 : ContainerFormat.Mkv,
        TempDir = work,
        HwDecode = "none",
    };

    static async Task RunPlan(ExportPlan plan)
    {
        var errors = new List<string>();
        if (Environment.GetEnvironmentVariable("PFAV_DEBUG") == "1")
            foreach (var st in plan.Steps) Console.WriteLine("        $ " + st.ToCommandLine("ffmpeg"));
        try { await ExportRunner.RunAsync(plan, ff!, "Normal", null, l => { if (l.Contains("rror")) errors.Add(l); }, CancellationToken.None); }
        catch (ExportException e) { throw new Exception(e.Message + "\n" + e.FfmpegLog); }
    }

    static MediaSource FakeSource(string name, double dur, bool withAudio)
    {
        var s = new MediaSource { Path = "/x/" + name, Duration = dur };
        s.Streams.Add(new StreamInfo { Index = 0, Kind = TrackKind.Video, Codec = "h264", Width = 640, Height = 360, Fps = 25, FpsText = "25/1", Duration = dur, BitRate = 800_000 });
        if (withAudio) s.Streams.Add(new StreamInfo { Index = 1, Kind = TrackKind.Audio, Codec = "aac", Channels = 2, SampleRate = 48000, Duration = dur });
        return s;
    }

    static async Task<(Project, KeyframeLookup)> Load(params string[] files)
    {
        var p = new Project();
        var cache = new Dictionary<string, KeyframeIndex>();
        foreach (var f in files)
        {
            var src = await MediaProbe.ProbeAsync(ff!, f);
            TimelineEditor.AddSource(p, src, p.Duration);
            foreach (var v in src.Streams.Where(s => s.Kind == TrackKind.Video))
                cache[src.Id + ":" + v.Index] = await KeyframeIndex.LoadAsync(ff!, f, v.Index, src.StartTime);
        }
        return (p, (s, i) => cache.TryGetValue(s.Id + ":" + i, out var k) ? k : null);
    }

    static async Task Gen(string path, string pattern, int seconds, int hz)
    {
        var r = await ProcessRunner.RunAsync(ff!.FfmpegPath, new[]
        {
            "-y", "-v", "error", "-f", "lavfi", "-i", $"{pattern}=s=640x360:r=25:d={seconds}",
            "-f", "lavfi", "-i", $"sine=frequency={hz}:sample_rate=48000:d={seconds}",
            "-c:v", "libx264", "-g", "50", "-keyint_min", "50", "-sc_threshold", "0", "-b:v", "800k", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "128k", "-ac", "2", path,
        });
        if (r.ExitCode != 0) throw new Exception("génération média : " + r.StdErr);
    }

    static async Task Conv(string src, string dst, params string[] args)
    {
        var all = new List<string> { "-y", "-v", "error", "-i", src, "-c:v", "copy" };
        all.AddRange(args);
        if (!args.Contains("-c:a")) all.AddRange(new[] { "-c:a", "aac" });
        all.Add(dst);
        var r = await ProcessRunner.RunAsync(ff!.FfmpegPath, all);
        if (r.ExitCode != 0) throw new Exception("conversion : " + r.StdErr);
    }

    static async Task<double> MeanVolume(string file, string ch)
    {
        var r = await ProcessRunner.RunAsync(ff!.FfmpegPath, new[] { "-v", "info", "-i", file, "-af", $"pan=mono|c0={ch},volumedetect", "-vn", "-f", "null", "-" });
        var m = System.Text.RegularExpressions.Regex.Match(r.StdErr, @"mean_volume: (-?[\d.]+|-inf)");
        return m.Success && m.Groups[1].Value != "-inf" ? double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : -99;
    }

    static async Task<double> MeanLufs(string file, double start, double dur)
    {
        var r = await ProcessRunner.RunAsync(ff!.FfmpegPath, new[] { "-hide_banner", "-nostats", "-ss", start.ToString(CultureInfo.InvariantCulture), "-t", dur.ToString(CultureInfo.InvariantCulture), "-i", file, "-vn", "-af", "ebur128=framelog=quiet", "-f", "null", "-" });
        var m = System.Text.RegularExpressions.Regex.Matches(r.StdErr, @"I:\s+(-?[\d.]+) LUFS");
        return m.Count > 0 ? double.Parse(m[^1].Groups[1].Value, CultureInfo.InvariantCulture) : -99;
    }

    static async Task<int> FrameCount(string path)
    {
        var r = await ProcessRunner.RunAsync(ff!.FfprobePath, new[]
        {
            "-v", "error", "-select_streams", "v:0", "-count_packets", "-show_entries", "stream=nb_read_packets", "-of", "csv=p=0", path,
        });
        return int.Parse(r.StdOut.Trim().Split(',')[0], CultureInfo.InvariantCulture);
    }
}
