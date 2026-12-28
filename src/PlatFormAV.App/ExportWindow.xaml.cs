using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PlatFormAV.Core.Export;
using PlatFormAV.Core.Hardware;
using PlatFormAV.Core.Media;
using PlatFormAV.Core.Models;
using PlatFormAV.Core.Settings;
using static PlatFormAV.App.UiHelpers;

namespace PlatFormAV.App;

public partial class ExportWindow : Window
{
    private readonly RadioButton _lossless = new() { Content = "Sans recompression — copie des flux (coupes alignées sur les images clés)", IsChecked = true, GroupName = "mode" };
    private readonly RadioButton _encode = new() { Content = "Encodage HEVC / x265 — qualité optimisée, débit ≥ source", GroupName = "mode" };
    private readonly TextBox _output = Box("", 520);
    private readonly ComboBox _container = Combo(("MKV", ContainerFormat.Mkv), ("MP4", ContainerFormat.Mp4));
    private readonly StackPanel _encPanel = new();
    private readonly ComboBox _encoder = Combo(("Automatique", VideoEncoder.Auto), ("x265 – processeur", VideoEncoder.X265Cpu),
        ("NVIDIA NVENC", VideoEncoder.Nvenc), ("AMD AMF", VideoEncoder.Amf), ("Intel Quick Sync", VideoEncoder.Qsv));
    private readonly ComboBox _preset = Combo(("ultrafast", "ultrafast"), ("superfast", "superfast"), ("veryfast", "veryfast"), ("faster", "faster"), ("fast", "fast"),
        ("medium", "medium"), ("slow", "slow"), ("slower", "slower"), ("veryslow", "veryslow"));
    private readonly ComboBox _rate = Combo(("Débit de la source × facteur", RateMode.MatchSource), ("Qualité constante (CRF)", RateMode.Crf));
    private readonly TextBox _factor = Box("1.10", 60);
    private readonly TextBox _crf = Box("16", 60);
    private readonly CheckBox _tenBit = new() { Content = "10 bits" };
    private readonly CheckBox _twoPass = new() { Content = "Deux passes (x265 CPU)" };
    private readonly CheckBox _audioCopy = new() { Content = "Audio : copie sans recompression quand possible" };
    private readonly ComboBox _audioCodec = Combo(("Automatique", "auto"), ("FLAC", "flac"), ("AAC", "aac"), ("AC-3", "ac3"), ("E-AC-3", "eac3"));
    private readonly TextBlock _hint = Note("");

    private CancellationTokenSource? _cts;
    private bool _running;
    private ExportPlan? _lastPlan;

    public ExportWindow()
    {
        InitializeComponent();
        var wa = SystemParameters.WorkArea;
        MaxHeight = wa.Height; MaxWidth = wa.Width;
        Height = Math.Min(Height, wa.Height - 40);
        Width = Math.Min(Width, wa.Width - 40);
        var s = AppState.Settings;
        Select(_container, s.Container);
        Select(_encoder, s.Encoder);
        Select(_preset, s.X265Preset);
        Select(_rate, s.RateMode);
        _factor.Text = s.BitrateFactor.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        _crf.Text = s.Crf.ToString();
        _tenBit.IsChecked = s.TenBit;
        _twoPass.IsChecked = s.TwoPass;
        _audioCopy.IsChecked = s.AudioCopyWhenPossible;
        Select(_audioCodec, s.AudioCodec);

        _encode.IsChecked = AppState.Project.Recompress;
        _lossless.IsChecked = !AppState.Project.Recompress;
        Form.Children.Add(_lossless);
        Form.Children.Add(_encode);
        Form.Children.Add(_hint);
        var outRow = new DockPanel { LastChildFill = true };
        var browse = new Button { Content = "Parcourir…", Margin = new Thickness(8, 0, 0, 0) };
        browse.Click += OnBrowse;
        DockPanel.SetDock(browse, Dock.Right);
        outRow.Children.Add(browse);
        _output.Width = double.NaN;
        outRow.Children.Add(_output);
        Row(Form, "Fichier de sortie", outRow, "Chemin du fichier créé. L'extension suit le conteneur choisi. Un fichier existant est remplacé après confirmation.");
        Row(Form, "Conteneur", _container, "MKV : accepte tous les codecs (FLAC, TrueHD, DTS, sous-titres…), recommandé. MP4 : plus compatible avec les lecteurs et téléviseurs, mais limité en audio (AAC, AC-3).");

        Row(_encPanel, "Encodeur", _encoder, "x265 (CPU) : meilleure qualité par débit, plus lent. NVENC / AMF / QSV : encodage par la carte graphique, bien plus rapide, qualité un peu inférieure à débit égal. Automatique : GPU seulement avec un preset rapide.");
        Row(_encPanel, "Preset x265", _preset, "Compromis vitesse / compression. Plus le preset est lent (slow, slower…), meilleure est la qualité à débit égal, au prix d'un temps d'encodage plus long.");
        Row(_encPanel, "Contrôle du débit", _rate, "Débit de la source × facteur : le débit cible suit celui de la source (jamais en dessous). Qualité constante (CRF/CQ) : la qualité est fixe, le débit varie selon la complexité de l'image.");
        FillSizes();
        Row(_encPanel, "Dimensions de sortie", _size, "Les vidéos sont ajustées à ces dimensions en gardant leurs proportions : bandes noires si elles sont plus petites ou d'un autre format, réduction si plus grandes.");
        FillAudio();
        Row(_encPanel, "Audio de sortie", _achan, "Les pistes mono/stéréo sont réellement converties : voix renforcées sur le canal central, LFE 20–120 Hz, ambiances sur les surround. Un format multicanal vers stéréo est mixé avec le centre favorisé.");
        Row(_encPanel, "Fréquence audio", _asr, "Rééchantillonnage Lanczos/swr haute précision (cutoff 0,97).");
        _eqTarget.ItemsSource = new[]
        {
            new AudioItem("", 0, "Automatique — niveau moyen des passages"),
            new AudioItem("", -14, "−14 LUFS (streaming)"),
            new AudioItem("", -16, "−16 LUFS (web, podcast)"),
            new AudioItem("", -23, "−23 LUFS (EBU R128, TV)"),
        };
        _eqTarget.SelectedIndex = 0;
        var eqRow = new StackPanel { Orientation = Orientation.Horizontal };
        eqRow.Children.Add(_eq);
        eqRow.Children.Add(_eqTarget);
        Row(_encPanel, "Volume", eqRow, "Mesure le volume perçu (EBU R128, LUFS) de chaque passage audio et corrige son gain pour qu'ils sonnent au même niveau, avec un limiteur de crête à −0,5 dBFS. Appliqué seulement si l'écart dépasse 1,5 LU (ou si un niveau cible est choisi). Gain borné à ±12 dB.");
        Row(_encPanel, "Voix", _voice, "À l'upmix mono/stéréo vers 5.1 ou 7.1 : le centre reçoit les voix et dialogues, filtrés, égalisés (présence 2,8 kHz) et légèrement compressés pour rester intelligibles. Désactivé : centre neutre.");
        Row(_encPanel, "Facteur de débit (≥ 1)", _factor, "Débit cible = débit vidéo de la source × facteur.");
        Row(_encPanel, "CRF / CQ", _crf, "Niveau de qualité en mode qualité constante : plus bas = meilleure qualité et fichier plus gros. 16–18 est visuellement transparent. Sans effet en mode « débit de la source × facteur ».");
        _tenBit.ToolTip = "Encode en 10 bits par couche : dégradés plus fins (moins de bandes), recommandé même pour une source 8 bits. Automatique pour les sources HDR.";
        _twoPass.ToolTip = "Encodage en deux passes (x265 CPU, débit de la source × facteur) : répartition du débit plus précise, durée presque doublée.";
        _audioCopy.ToolTip = "Si une piste audio n'est ni coupée en plusieurs morceaux, ni modifiée (gain, vitesse, canaux, fréquence), elle est copiée telle quelle, sans perte.";
        _lossless.ToolTip = "Copie des flux sans les recoder : qualité strictement identique et export très rapide. Les coupes reculent sur l'image clé précédente ; position, taille, vitesse et conversions sont ignorées.";
        _encode.ToolTip = "Recode la timeline en HEVC/x265 : permet la composition des pistes vidéo, les dimensions de sortie, la vitesse et la conversion audio.";
        var checks = new WrapPanel();
        foreach (var c in new UIElement[] { _tenBit, _twoPass, _audioCopy })
        {
            ((FrameworkElement)c).Margin = new Thickness(0, 2, 18, 2);
            checks.Children.Add(c);
        }
        _encPanel.Children.Add(checks);
        Row(_encPanel, "Codec audio (si recompression)", _audioCodec, "Codec utilisé quand l'audio doit être recodé (conversion de canaux, fréquence, gain, vitesse). Automatique : FLAC sans perte en MKV, AAC en MP4. AC-3 / E-AC-3 sont limités à 5.1.");
        Form.Children.Add(_encPanel);

        _lossless.Checked += (_, _) => UpdateMode();
        _encode.Checked += (_, _) => UpdateMode();
        _container.SelectionChanged += (_, _) => FixExtension();
        UpdateMode();

        var first = AppState.Project.Sources.FirstOrDefault();
        var dir = !string.IsNullOrEmpty(s.LastExportDir) && Directory.Exists(s.LastExportDir) ? s.LastExportDir
            : first != null ? Path.GetDirectoryName(first.Path) ?? "" : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        _output.Text = Path.Combine(dir, (string.IsNullOrWhiteSpace(AppState.Project.Name) || AppState.Project.Name == "Sans titre" ? "montage" : AppState.Project.Name)
                                         + (Value<ContainerFormat>(_container) == ContainerFormat.Mp4 ? ".mp4" : ".mkv"));
    }

    private readonly ComboBox _size = new() { MinWidth = 300, HorizontalAlignment = HorizontalAlignment.Left };

    private readonly ComboBox _achan = new() { MinWidth = 300, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ComboBox _asr = new() { MinWidth = 300, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly CheckBox _eq = new() { Content = "Égaliser entre les passages", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
    private readonly ComboBox _eqTarget = new() { MinWidth = 250 };
    private readonly Dictionary<string, double?> _loudCache = new();
    private readonly CheckBox _voice = new() { Content = "Renforcer les voix (canal central) à l'upmix", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };

    private sealed record AudioItem(string Key, int Value, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>Formats audio présents sur la table de montage, puis dispositions et fréquences usuelles.</summary>
    private void FillAudio()
    {
        var p = AppState.Project;
        var st = p.AllClips.Where(c => p.TrackOf(c)?.Kind == TrackKind.Audio)
            .Select(c => p.Source(c.SourceId)?.Stream(c.StreamIndex)).Where(x => x != null && x.Channels > 0).Select(x => x!).ToList();
        var chans = st.Select(x => x.Channels).Distinct().OrderByDescending(x => x).ToList();
        var items = new List<AudioItem>
        {
            new("auto", 0, chans.Count > 0 ? $"Automatique — par piste, le plus de canaux ({AudioConvert.Describe(chans[0])})" : "Automatique"),
        };
        var seen = new HashSet<string>();
        void Add(string key, string label) { if (seen.Add(key)) items.Add(new AudioItem(key, 0, label)); }
        foreach (var c in chans) Add(AudioConvert.Target("auto", c), $"{AudioConvert.Describe(c)}  (sur la table de montage)");
        Add("stereo", "Stéréo 2.0"); Add(AudioConvert.L51, "5.1 (AC-3 : L R C LFE Ls Rs)"); Add(AudioConvert.L71, "7.1"); Add("mono", "Mono");
        // Les clés internes : 5.1(side) ↔ "5.1"
        _achan.ItemsSource = items;
        _achan.SelectedIndex = 0;

        var rates = st.Select(x => x.SampleRate).Where(r => r > 0).Distinct().OrderByDescending(r => r).ToList();
        var ri = new List<AudioItem> { new("", 0, rates.Count > 0 ? $"Automatique — la plus élevée ({rates[0] / 1000.0:0.#} kHz)" : "Automatique") };
        foreach (var r in rates) ri.Add(new AudioItem("", r, $"{r / 1000.0:0.#} kHz  (sur la table de montage)"));
        foreach (var r in new[] { 96000, 48000, 44100 }) if (!rates.Contains(r)) ri.Add(new AudioItem("", r, $"{r / 1000.0:0.#} kHz"));
        _asr.ItemsSource = ri;
        _asr.SelectedIndex = 0;
    }

    private sealed record SizeItem(int W, int H, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>Dimensions présentes sur la table de montage, puis tailles usuelles.</summary>
    private void FillSizes()
    {
        var p = AppState.Project;
        var used = p.AllClips.Where(c => p.TrackOf(c)?.Kind == TrackKind.Video)
            .Select(c => p.Source(c.SourceId)?.Stream(c.StreamIndex)).Where(st => st != null && st.Width > 0)
            .GroupBy(st => (st!.Width / 2 * 2, st.Height / 2 * 2)).OrderByDescending(g => (long)g.Key.Item1 * g.Key.Item2).Select(g => g.Key).ToList();
        var items = new List<SizeItem>();
        if (p.Width >= 16 && p.Height >= 16) items.Add(new SizeItem(0, 0, $"Zone de travail du projet ({p.Width}x{p.Height})"));
        else if (used.Count > 0) items.Add(new SizeItem(0, 0, $"Automatique — plus grande vidéo ({used[0].Item1}x{used[0].Item2})"));
        else items.Add(new SizeItem(0, 0, "Automatique"));
        foreach (var (w, h) in used) items.Add(new SizeItem(w, h, $"{w} x {h}  (sur la table de montage)"));
        foreach (var (w, h, n) in new[] { (3840, 2160, "4K UHD"), (2560, 1440, "QHD"), (1920, 1080, "Full HD"), (1280, 720, "HD"), (854, 480, "480p") })
            if (!used.Contains((w, h))) items.Add(new SizeItem(w, h, $"{w} x {h}  ({n})"));
        _size.ItemsSource = items;
        _size.SelectedIndex = 0;
    }

    private void UpdateMode()
    {
        var enc = _encode.IsChecked == true;
        _encPanel.Visibility = enc ? Visibility.Visible : Visibility.Collapsed;
        _hint.Text = enc
            ? "Encode la timeline complète (pistes vidéo superposées, trous, gain audio). L'audio est copié tel quel quand la piste n'est pas modifiée."
            : "Aucune recompression : les flux sont copiés tels quels. Les coupes reculent sur l'image clé précédente ; les vides d'une piste sont refermés ; une seule piste vidéo par flux de sortie.";
    }

    private void FixExtension()
    {
        if (string.IsNullOrWhiteSpace(_output.Text)) return;
        _output.Text = Path.ChangeExtension(_output.Text, Value<ContainerFormat>(_container) == ContainerFormat.Mp4 ? ".mp4" : ".mkv");
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var mp4 = Value<ContainerFormat>(_container) == ContainerFormat.Mp4;
        var dlg = new SaveFileDialog
        {
            Filter = mp4 ? "MP4 (*.mp4)|*.mp4" : "Matroska (*.mkv)|*.mkv",
            FileName = Path.GetFileName(_output.Text),
            InitialDirectory = Path.GetDirectoryName(_output.Text),
        };
        if (dlg.ShowDialog(this) == true) _output.Text = dlg.FileName;
    }

    private ExportOptions BuildOptions()
    {
        var o = ExportOptions.From(AppState.Settings);
        if (!string.IsNullOrWhiteSpace(AppState.Project.Perf.TempDir)) o.TempDir = AppState.Project.Perf.TempDir;
        o.OutputPath = _output.Text.Trim();
        o.Mode = _encode.IsChecked == true ? ExportMode.EncodeX265 : ExportMode.Lossless;
        o.Container = Value<ContainerFormat>(_container);
        o.Encoder = Value<VideoEncoder>(_encoder);
        o.X265Preset = Value<string>(_preset);
        o.RateMode = Value<RateMode>(_rate);
        o.BitrateFactor = Math.Clamp(Dbl(_factor, 1.10), 1.0, 4.0);
        o.Crf = Math.Clamp(Int(_crf, 16), 0, 51);
        if (_achan.SelectedItem is AudioItem ai) o.AudioChannels = ai.Key == AudioConvert.L51 ? "5.1" : ai.Key == AudioConvert.L71 ? "7.1" : ai.Key;
        if (_asr.SelectedItem is AudioItem ri) o.AudioSampleRate = ri.Value;
        o.DialogBoost = _voice.IsChecked == true;
        o.EqualizeLoudness = _eq.IsChecked == true;
        o.LoudnessTarget = (_eqTarget.SelectedItem as AudioItem)?.Value ?? 0;
        if (_size.SelectedItem is SizeItem si) { o.OutWidth = si.W; o.OutHeight = si.H; }
        o.TenBit = _tenBit.IsChecked == true;
        o.TwoPass = _twoPass.IsChecked == true;
        o.AudioCopyWhenPossible = _audioCopy.IsChecked == true;
        o.AudioCodec = Value<string>(_audioCodec);
        // En mode Auto, l'encodeur matériel n'est retenu que si l'utilisateur a choisi un preset rapide.
        return o;
    }

    private async Task<ExportPlan?> BuildPlanAsync(ExportOptions o)
    {
        var project = AppState.Project;
        var tools = AppState.Tools!;
        var cache = new Dictionary<string, KeyframeIndex?>();
        if (o.Mode == ExportMode.EncodeX265)
        {
            // Projets enregistrés avant la 1.5.0 : ordre des trames (désentrelacement) et métadonnées HDR à relire une fois.
            foreach (var src in project.Sources)
            {
                try { if (await MediaProbe.EnrichAsync(tools, src)) Log($"Qualité : analyse complémentaire de {src.FileName} (entrelacement, HDR)."); }
                catch (Exception ex) { Log("Analyse complémentaire impossible : " + ex.Message); }
            }
        }
        if (o.Mode == ExportMode.Lossless)
        {
            foreach (var c in project.AllClips.Where(c => project.TrackOf(c)?.Kind == TrackKind.Video))
            {
                var src = project.Source(c.SourceId);
                if (src == null) continue;
                var key = src.Id + ":" + c.StreamIndex;
                if (cache.ContainsKey(key)) continue;
                Log($"Lecture des images clés de {src.FileName}…");
                cache[key] = await AppState.KeyframesAsync(src, c.StreamIndex);
            }
        }
        if (o.Mode == ExportMode.EncodeX265 && o.EqualizeLoudness)
        {
            foreach (var c in project.AllClips.Where(c => project.TrackOf(c)?.Kind == TrackKind.Audio))
            {
                var src = project.Source(c.SourceId);
                if (src == null) continue;
                var key = $"{src.Id}:{c.StreamIndex}:{c.SourceIn:0.###}:{c.SourceLength:0.###}";
                if (!_loudCache.TryGetValue(key, out var lufs))
                {
                    Log($"Mesure du volume de « {c.Name} »…");
                    lufs = await LoudnessAnalyzer.MeasureAsync(tools, src, c);
                    _loudCache[key] = lufs;
                }
                if (lufs.HasValue) o.ClipLoudness[c.Id] = lufs.Value;
            }
        }
        try
        {
            return ExportPlanner.Build(project, o, (s, i) => cache.TryGetValue(s.Id + ":" + i, out var k) ? k : null, AppState.Hardware, tools);
        }
        catch (Exception ex)
        {
            Log("✖ " + ex.Message);
            return null;
        }
    }

    private async void OnCheck(object sender, RoutedEventArgs e)
    {
        var o = BuildOptions();
        if (string.IsNullOrWhiteSpace(o.OutputPath)) o.OutputPath = Path.Combine(Path.GetTempPath(), "apercu.mkv");
        var plan = await BuildPlanAsync(o);
        if (plan == null) return;
        _lastPlan = plan;
        Log($"Plan : {plan.Summary}  ({plan.Steps.Count} étape(s))");
        if (plan.Warnings.Count == 0) Log("Aucun avertissement.");
        foreach (var n in plan.Notes) Log("• " + n);
        foreach (var w in plan.Warnings) Log("⚠ " + w);
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        if (_lastPlan == null) { Log("Cliquez d'abord sur « Vérifier le plan »."); return; }
        var sb = new StringBuilder();
        foreach (var s in _lastPlan.Steps) sb.AppendLine(s.ToCommandLine(AppState.Tools!.FfmpegPath)).AppendLine();
        Clipboard.SetText(sb.ToString());
        Log("Commandes copiées dans le presse-papiers.");
    }

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        if (_running) { _cts?.Cancel(); return; }
        var o = BuildOptions();
        if (string.IsNullOrWhiteSpace(o.OutputPath)) { Log("✖ Choisissez un fichier de sortie."); return; }
        if (File.Exists(o.OutputPath) &&
            MessageBox.Show(this, "Le fichier existe déjà. Le remplacer ?", "Exporter", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (o.Mode == ExportMode.Lossless)
        {
            var mm = ExportPlanner.FormatMismatches(AppState.Project);
            if (mm.Count > 0)
            {
                var r = MessageBox.Show(this,
                    "Ces éléments exigent la recompression :\n\n" + string.Join("\n", mm) +
                    "\n\nSans recompression, ils seront ignorés ou altérés.\nExporter en x265 à la place ?",
                    "Recompression nécessaire", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
                if (r == MessageBoxResult.Cancel) return;
                if (r == MessageBoxResult.Yes) { _encode.IsChecked = true; o = BuildOptions(); }
            }
        }
        if (AppState.Project.Sources.Any(s => !File.Exists(s.Path)))
        {
            Log("✖ Certaines sources sont introuvables : " + string.Join(", ", AppState.Project.Sources.Where(s => !File.Exists(s.Path)).Select(s => s.FileName)));
            return;
        }

        SetRunning(true);
        _cts = new CancellationTokenSource();
        try
        {
            var plan = await BuildPlanAsync(o);
            if (plan == null) return;
            _lastPlan = plan;
            Log($"Plan : {plan.Summary}");
            foreach (var n in plan.Notes) Log("• " + n);
            foreach (var w in plan.Warnings) Log("⚠ " + w);

            var progress = new Progress<ExportProgress>(p =>
            {
                Bar.Value = p.Fraction;
                StepText.Text = $"{p.StepTitle} ({p.StepIndex}/{p.StepCount}) · {p.Fraction:P0}"
                                + (string.IsNullOrEmpty(p.Speed) ? "" : $" · vitesse {p.Speed}")
                                + (p.Eta.HasValue ? $" · reste ≈ {p.Eta.Value:hh\\:mm\\:ss}" : "");
            });
            var sw = Stopwatch.StartNew();
            await ExportRunner.RunAsync(plan, AppState.Tools!, AppState.Settings.ProcessPriority, progress, Log, _cts.Token);
            sw.Stop();

            AppState.Settings.LastExportDir = Path.GetDirectoryName(o.OutputPath) ?? "";
            AppState.Save();
            await ReportAsync(o, sw.Elapsed);
            OpenBtn.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) { Log("Export annulé."); StepText.Text = "Annulé"; Bar.Value = 0; }
        catch (ExportException ex)
        {
            Log("✖ " + ex.Message);
            Log(ex.FfmpegLog);
            MessageBox.Show(this, ex.Message + "\n\nConsultez le journal de la fenêtre pour le détail.", "Export échoué", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception ex) { Log("✖ " + ex.Message); }
        finally { SetRunning(false); }
    }

    private async Task ReportAsync(ExportOptions o, TimeSpan elapsed)
    {
        try
        {
            var size = new FileInfo(o.OutputPath).Length;
            var res = await MediaProbe.ProbeAsync(AppState.Tools!, o.OutputPath);
            var kbps = res.Duration > 0 ? size * 8 / res.Duration / 1000 : 0;
            Log($"✔ Terminé en {elapsed:hh\\:mm\\:ss} · {size / 1048576.0:0.#} Mo · débit global ≈ {kbps:0} kb/s · durée {Fmt.Timecode(res.Duration)}");
            if (o.Mode == ExportMode.EncodeX265)
            {
                var srcMax = AppState.Project.Sources.SelectMany(s => s.Streams).Where(s => s.Kind == TrackKind.Video).Select(s => s.BitRate).DefaultIfEmpty(0).Max() / 1000;
                var outV = res.FirstVideo?.BitRate / 1000 ?? 0;
                if (outV > 0 && srcMax > 0)
                    Log($"Débit vidéo : source ≈ {srcMax} kb/s → sortie ≈ {outV} kb/s" + (outV + 1 < srcMax ? "  ⚠ inférieur à la source" : "  ✔ ≥ source"));
            }
            StepText.Text = "Terminé";
        }
        catch { StepText.Text = "Terminé"; }
    }

    private void SetRunning(bool on)
    {
        _running = on;
        StartBtn.Content = on ? "Annuler l'export" : "Exporter";
        Form.IsEnabled = !on;
        CheckBtn.IsEnabled = !on;
        CloseBtn.IsEnabled = !on;
        if (on) { Bar.Value = 0; StepText.Text = "Préparation…"; OpenBtn.Visibility = Visibility.Collapsed; }
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var o = _output.Text.Trim();
        if (File.Exists(o)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{o}\"") { UseShellExecute = true });
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void Log(string line)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => Log(line)); return; }
        if (LogBox.Text.Length > 200_000) LogBox.Text = LogBox.Text[100_000..];
        LogBox.AppendText(line + Environment.NewLine);
        LogBox.ScrollToEnd();
    }
}
