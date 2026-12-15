using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PlatFormAV.Core.Hardware;
using PlatFormAV.Core.Settings;
using PlatFormAV.Core.Tools;
using PlatFormAV.Core.Update;
using static PlatFormAV.App.UiHelpers;

namespace PlatFormAV.App;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _s = SettingsStore.Clone(AppState.Settings);

    private readonly TextBlock _hwInfo = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    private readonly ComboBox _profile = Combo(("Qualité maximale (x265 CPU, preset lent)", OptimizationProfile.Quality),
                                               ("Équilibré (GPU si disponible, machine réactive)", OptimizationProfile.Balanced),
                                               ("Vitesse maximale (GPU / preset rapide)", OptimizationProfile.Speed));
    private readonly ComboBox _encoder = Combo(("Automatique", VideoEncoder.Auto), ("x265 – processeur (qualité maximale)", VideoEncoder.X265Cpu),
                                               ("NVIDIA NVENC (HEVC)", VideoEncoder.Nvenc), ("AMD AMF (HEVC)", VideoEncoder.Amf), ("Intel Quick Sync (HEVC)", VideoEncoder.Qsv));
    private readonly TextBox _threads = Box("0", 60);
    private readonly ComboBox _preset = Combo(("ultrafast", "ultrafast"), ("superfast", "superfast"), ("veryfast", "veryfast"), ("faster", "faster"), ("fast", "fast"),
                                              ("medium", "medium"), ("slow", "slow"), ("slower", "slower"), ("veryslow", "veryslow"));
    private readonly ComboBox _hwDecode = Combo(("Automatique", "auto"), ("Désactivé", "none"), ("NVIDIA CUDA", "cuda"), ("Direct3D 11 (AMD/Intel/NVIDIA)", "d3d11va"), ("DXVA2", "dxva2"), ("Intel QSV", "qsv"));
    private readonly ComboBox _priority = Combo(("Normale", "Normal"), ("Réduite (garde le PC réactif)", "BelowNormal"), ("Élevée", "High"));
    private readonly TextBox _lookahead = Box("0", 60);
    private readonly TextBox _queue = Box("512", 70);
    private readonly TextBox _mux = Box("1024", 70);
    private readonly TextBox _hwMax = Box("6", 60);
    private readonly TextBox _temp = Box("", 360);

    private readonly ComboBox _container = Combo(("MKV (recommandé, accepte tous les codecs)", ContainerFormat.Mkv), ("MP4", ContainerFormat.Mp4));
    private readonly ComboBox _rate = Combo(("Débit de la source × facteur (qualité ≥ source)", RateMode.MatchSource), ("Qualité constante (CRF / CQ)", RateMode.Crf));
    private readonly TextBox _factor = Box("1.10", 60);
    private readonly TextBox _crf = Box("16", 60);
    private readonly CheckBox _tenBit = new() { Content = "Encoder en 10 bits (moins de bandes de couleur, meilleur rendement)" };
    private readonly CheckBox _twoPass = new() { Content = "Deux passes (x265 CPU uniquement, plus lent, débit plus précis)" };
    private readonly CheckBox _audioCopy = new() { Content = "Copier l'audio sans recompression quand la piste n'est pas modifiée" };
    private readonly ComboBox _audioCodec = Combo(("Automatique (FLAC en MKV, AAC en MP4)", "auto"), ("FLAC (sans perte)", "flac"), ("AAC", "aac"), ("Dolby Digital AC-3", "ac3"), ("Dolby Digital Plus E-AC-3", "eac3"));

    private readonly TextBlock _appInfo = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _repo = Box("", 300);
    private readonly CheckBox _autoCheck = new() { Content = "Rechercher les mises à jour au démarrage" };
    private readonly Button _checkApp = new() { Content = "Rechercher une mise à jour" };
    private readonly Button _installApp = new() { Content = "Installer", IsEnabled = false };
    private readonly TextBlock _ffInfo = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _ffDir = Box("", 360);
    private readonly Button _updateFf = new() { Content = "Installer / mettre à jour FFmpeg" };
    private readonly TextBlock _ffmsInfo = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
    private readonly TextBlock _tessInfo = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
    private readonly TextBox _ocrLangs = Box("fra,eng", 200);
    private readonly Button _updateFfms = new() { Content = "Installer / mettre à jour FFMS2" };
    private readonly Button _updateTess = new() { Content = "Installer / mettre à jour Tesseract" };
    private readonly Button _getLangs = new() { Content = "Télécharger les langues" };
    private readonly ProgressBar _prog = new() { Visibility = Visibility.Collapsed, Minimum = 0, Maximum = 1, Margin = new Thickness(0, 6, 0, 0) };
    private UpdateInfo? _pending;

    public SettingsWindow()
    {
        InitializeComponent();
        BuildUi();
        LoadControls();
        RefreshHardwareText();
        RefreshUpdateText();
    }

    private void BuildUi()
    {
        // ── Matériel ──
        var hw = Group(Root, "Matériel détecté et optimisation");
        var hb = Body(hw);
        hb.Children.Add(_hwInfo);
        var hbtns = new StackPanel { Orientation = Orientation.Horizontal };
        var detect = new Button { Content = "Détecter à nouveau" };
        detect.Click += async (_, _) => await DetectAsync();
        var optimize = new Button { Content = "Optimiser automatiquement", Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x27, 0x45, 0x6E)) };
        optimize.Click += (_, _) => Optimize();
        hbtns.Children.Add(detect);
        hbtns.Children.Add(optimize);
        hb.Children.Add(hbtns);
        Row(hb, "Profil d'optimisation", _profile, "Règle le processeur, la carte graphique et la mémoire selon la machine.");
        hb.Children.Add(Note("« Optimiser automatiquement » choisit l'encodeur, le nombre de threads, le décodage matériel, les files d'attente (selon la RAM) et la priorité du processus d'après le matériel détecté. Vous pouvez ensuite ajuster à la main."));

        var enc = Group(Root, "Encodage et ressources");
        var eb = Body(enc);
        Row(eb, "Encodeur vidéo HEVC", _encoder, "Automatique : GPU uniquement si un preset rapide est choisi, sinon x265 CPU (meilleure qualité par débit).");
        Row(eb, "Threads CPU (0 = automatique)", _threads, "Nombre de threads utilisés par x265 et les filtres. 0 : FFmpeg choisit selon le processeur.");
        Row(eb, "Preset x265", _preset, "Plus lent = meilleure compression à débit égal.");
        Row(eb, "Décodage matériel", _hwDecode, "Accélère la lecture des sources (H.264/HEVC) pendant l'export.");
        Row(eb, "Priorité du processus FFmpeg", _priority, "Priorité Windows de l'export. « Réduite » garde la machine réactive pendant l'encodage ; « Élevée » l'accélère.");
        Row(eb, "Lookahead de débit (0 = défaut)", _lookahead, "Plus haut = meilleure répartition du débit, plus de RAM.");
        Row(eb, "File d'entrée (thread_queue_size)", _queue, "Augmenter avec plus de RAM pour lisser les sources lentes.");
        Row(eb, "File de multiplexage (max_muxing_queue_size)", _mux, "Taille de la file de paquets avant écriture du fichier. À augmenter si FFmpeg signale « Too many packets buffered ».");
        Row(eb, "Clips vidéo max. en décodage matériel", _hwMax, "Chaque clip ouvre une session de décodage ; borné selon la mémoire vidéo.");
        var tempRow = new StackPanel { Orientation = Orientation.Horizontal };
        tempRow.Children.Add(_temp);
        var browseTemp = new Button { Content = "…" };
        browseTemp.Click += (_, _) =>
        {
            var d = new OpenFolderDialog { Title = "Dossier temporaire" };
            if (d.ShowDialog(this) == true) _temp.Text = d.FolderName;
        };
        tempRow.Children.Add(browseTemp);
        Row(eb, "Dossier temporaire (segments)", tempRow, "Idéalement un SSD rapide avec de la place libre (vide = dossier temporaire Windows).");

        // ── Export ──
        var ex = Group(Root, "Export : valeurs par défaut");
        var xb = Body(ex);
        Row(xb, "Conteneur", _container, "Conteneur par défaut des exports : MKV (tous les codecs) ou MP4 (compatibilité).");
        Row(xb, "Contrôle du débit vidéo", _rate, "Débit de la source × facteur, ou qualité constante (CRF/CQ).");
        Row(xb, "Facteur de débit (≥ 1,00)", _factor, "Débit cible = débit vidéo de la source × facteur. 1,10 (défaut) garantit un débit au moins égal à celui de la source la plus riche, avec une marge.");
        Row(xb, "CRF / CQ (si qualité constante)", _crf, "Plus bas = meilleure qualité. 16–18 ≈ visuellement transparent.");
        xb.Children.Add(_tenBit);
        xb.Children.Add(_twoPass);
        xb.Children.Add(_audioCopy);
        Row(xb, "Codec audio si recompression", _audioCodec, "Codec utilisé quand l'audio doit être recodé. Automatique : FLAC en MKV, AAC en MP4.");

        // ── Mises à jour ──
        var up = Group(Root, "Mises à jour (GitHub)");
        var ub = Body(up);
        ub.Children.Add(_appInfo);
        Row(ub, "Dépôt de l'application", _repo, "Format propriétaire/dépôt. Les mises à jour sont des releases GitHub (PlatFormAV-win-x64.zip + .sha256).");
        ub.Children.Add(_autoCheck);
        var ab = new StackPanel { Orientation = Orientation.Horizontal };
        _checkApp.Click += async (_, _) => await CheckAppAsync();
        _installApp.Click += async (_, _) => await InstallAppAsync();
        ab.Children.Add(_checkApp);
        ab.Children.Add(_installApp);
        ub.Children.Add(ab);
        ub.Children.Add(new Separator { Margin = new Thickness(0, 8, 0, 8) });
        ub.Children.Add(_ffInfo);
        var ffRow = new StackPanel { Orientation = Orientation.Horizontal };
        ffRow.Children.Add(_ffDir);
        var browseFf = new Button { Content = "…" };
        browseFf.Click += (_, _) =>
        {
            var d = new OpenFolderDialog { Title = "Dossier contenant ffmpeg et ffprobe" };
            if (d.ShowDialog(this) == true) _ffDir.Text = d.FolderName;
        };
        ffRow.Children.Add(browseFf);
        Row(ub, "Dossier FFmpeg personnalisé", ffRow, "Vide = dossier « codec » à côté de l'application.");
        _updateFf.Click += async (_, _) => await UpdateFfmpegAsync();
        ub.Children.Add(_updateFf);
        ub.Children.Add(_prog);

        // ── Outils complémentaires (portables, dans « codec ») ──
        var ex2 = Group(Root, "Outils complémentaires (portables)");
        var xb2 = Body(ex2);
        xb2.Children.Add(Note("Installés dans le dossier « codec » à côté de l'application, sans installation système. Vous pouvez aussi y déposer les fichiers à la main : codec\\ffms2\\ffms2.dll et codec\\tesseract\\tesseract.exe (avec son dossier tessdata)."));
        xb2.Children.Add(_ffmsInfo);
        xb2.Children.Add(Note("FFMS2 : décodeur à accès direct. L'aperçu des vidéos originales (sans proxy) devient bien plus rapide quand on se déplace dans la vidéo."));
        _updateFfms.Click += async (_, _) => await UpdateFfmsAsync();
        xb2.Children.Add(_updateFfms);
        xb2.Children.Add(new Separator { Margin = new Thickness(0, 8, 0, 8) });
        xb2.Children.Add(_tessInfo);
        xb2.Children.Add(Note("Tesseract : lit le texte des sous-titres image (PGS, VobSub, DVB) pour en faire des sous-titres texte (SRT). Clic droit sur un média du chutier › « Sous-titres image → texte (OCR) »."));
        _updateTess.Click += async (_, _) => await UpdateTesseractAsync();
        xb2.Children.Add(_updateTess);
        Row(xb2, "Langues de l'OCR", _ocrLangs, "Codes Tesseract séparés par des virgules : fra, eng, deu, spa, ita, por, nld, rus, jpn, chi_sim… Le modèle correspondant à la langue du flux est utilisé.");
        _getLangs.Click += async (_, _) => await GetLanguagesAsync();
        xb2.Children.Add(_getLangs);
        var openCodec = new Button { Content = "Ouvrir le dossier codec" };
        openCodec.Click += (_, _) =>
        {
            try { Directory.CreateDirectory(CodecDir()); System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(CodecDir()) { UseShellExecute = true }); } catch { }
        };
        xb2.Children.Add(openCodec);
    }

    // ── Chargement / enregistrement des contrôles ──

    private void LoadControls()
    {
        Select(_profile, _s.Profile);
        Select(_encoder, _s.Encoder);
        _threads.Text = _s.Threads.ToString();
        Select(_preset, _s.X265Preset);
        Select(_hwDecode, _s.HwDecode);
        Select(_priority, _s.ProcessPriority);
        _lookahead.Text = _s.RcLookahead.ToString();
        _queue.Text = _s.ThreadQueueSize.ToString();
        _mux.Text = _s.MaxMuxingQueue.ToString();
        _hwMax.Text = _s.HwDecodeMaxInputs.ToString();
        _temp.Text = _s.TempDir;

        Select(_container, _s.Container);
        Select(_rate, _s.RateMode);
        _factor.Text = _s.BitrateFactor.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        _crf.Text = _s.Crf.ToString();
        _tenBit.IsChecked = _s.TenBit;
        _twoPass.IsChecked = _s.TwoPass;
        _audioCopy.IsChecked = _s.AudioCopyWhenPossible;
        Select(_audioCodec, _s.AudioCodec);

        _repo.Text = _s.Repo;
        _autoCheck.IsChecked = _s.AutoCheckUpdates;
        _ffDir.Text = _s.FfmpegDir;
        _ocrLangs.Text = _s.OcrLanguages;
    }

    private void ReadControls()
    {
        _s.Profile = Value<OptimizationProfile>(_profile);
        _s.Encoder = Value<VideoEncoder>(_encoder);
        _s.Threads = Int(_threads, 0);
        _s.X265Preset = Value<string>(_preset);
        _s.HwDecode = Value<string>(_hwDecode);
        _s.ProcessPriority = Value<string>(_priority);
        _s.RcLookahead = Int(_lookahead, 0);
        _s.ThreadQueueSize = Math.Max(0, Int(_queue, 512));
        _s.MaxMuxingQueue = Math.Max(0, Int(_mux, 1024));
        _s.HwDecodeMaxInputs = Math.Max(1, Int(_hwMax, 6));
        _s.TempDir = _temp.Text.Trim();

        _s.Container = Value<ContainerFormat>(_container);
        _s.RateMode = Value<RateMode>(_rate);
        _s.BitrateFactor = Math.Clamp(Dbl(_factor, 1.10), 1.0, 4.0);
        _s.Crf = Math.Clamp(Int(_crf, 16), 0, 51);
        _s.TenBit = _tenBit.IsChecked == true;
        _s.TwoPass = _twoPass.IsChecked == true;
        _s.AudioCopyWhenPossible = _audioCopy.IsChecked == true;
        _s.AudioCodec = Value<string>(_audioCodec);

        _s.Repo = string.IsNullOrWhiteSpace(_repo.Text) ? "agentia-GIT/PlatFormAV" : _repo.Text.Trim();
        _s.AutoCheckUpdates = _autoCheck.IsChecked == true;
        _s.FfmpegDir = _ffDir.Text.Trim();
        _s.OcrLanguages = string.IsNullOrWhiteSpace(_ocrLangs.Text) ? "fra,eng" : _ocrLangs.Text.Trim();
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        ReadControls();
        AppState.Settings = _s;
        AppState.Save();
        DialogResult = true;
    }

    // ── Matériel ──

    private void RefreshHardwareText()
    {
        var hw = AppState.Hardware;
        if (hw == null)
        {
            _hwInfo.Text = AppState.Tools == null ? "Matériel non détecté : FFmpeg est requis (section Mises à jour)." : "Matériel non encore détecté.";
            return;
        }
        string Enc(VideoEncoder e, string name) => hw.Encoders.TryGetValue(e, out var s)
            ? $"{name} : {(s.Available ? "disponible" + (s.TenBit ? " (10 bits)" : " (8 bits)") : "indisponible")}"
            : $"{name} : non testé";
        _hwInfo.Text =
            $"Processeur : {hw.CpuName} – {hw.LogicalCores} threads\n" +
            $"Mémoire : {hw.TotalRamMb / 1024.0:0.#} Go\n" +
            $"Carte(s) graphique(s) : {(hw.Gpus.Count == 0 ? "aucune détectée" : string.Join(" ; ", hw.Gpus))}\n" +
            $"{Enc(VideoEncoder.Nvenc, "NVENC")} · {Enc(VideoEncoder.Qsv, "Quick Sync")} · {Enc(VideoEncoder.Amf, "AMF")}\n" +
            $"Accélérations de décodage : {(hw.HwAccels.Count == 0 ? "aucune" : string.Join(", ", hw.HwAccels))}";
    }

    private async Task DetectAsync()
    {
        if (AppState.Tools == null) { MessageBox.Show(this, "FFmpeg est requis pour tester les encodeurs.", "Paramètres"); return; }
        _hwInfo.Text = "Détection en cours (test réel des encodeurs matériels)…";
        try { AppState.Hardware = await HardwareProbe.DetectAsync(AppState.Tools); }
        catch (Exception ex) { _hwInfo.Text = "Échec de la détection : " + ex.Message; return; }
        RefreshHardwareText();
    }

    private void Optimize()
    {
        if (AppState.Hardware == null) { MessageBox.Show(this, "Lancez d'abord la détection du matériel.", "Paramètres"); return; }
        ReadControls();
        SettingsOptimizer.Apply(_s, AppState.Hardware, Value<OptimizationProfile>(_profile));
        LoadControls();
        MessageBox.Show(this,
            $"Réglages optimisés ({Value<OptimizationProfile>(_profile)}) :\n• Encodeur : {_s.Encoder}\n• Threads : {_s.Threads}\n• Preset x265 : {_s.X265Preset}\n" +
            $"• Décodage : {_s.HwDecode} (≤ {_s.HwDecodeMaxInputs} clips)\n• Files : {_s.ThreadQueueSize} / {_s.MaxMuxingQueue}\n• Lookahead : {_s.RcLookahead}\n\nCliquez sur « Enregistrer » pour les appliquer.",
            "Paramètres", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ── Mises à jour ──

    private void RefreshUpdateText()
    {
        _appInfo.Text = $"PlatFormAV v{AppUpdater.CurrentVersion()}";
        var stamp = FfmpegUpdater.InstalledStamp(CodecDir());
        _ffInfo.Text = AppState.Tools != null
            ? $"FFmpeg {AppState.Tools.Version}  ({Path.GetDirectoryName(AppState.Tools.FfmpegPath)})" + (stamp != null ? $"\nBuild installé par l'application : {stamp}" : "")
            : "FFmpeg n'est pas installé.";
        RefreshExtraText();
    }

    private void RefreshExtraText()
    {
        var f = ExtraToolsInstaller.Ffms2Status(CodecDir());
        _ffmsInfo.Text = f.Installed ? $"FFMS2 {f.Version}\n{f.Location}" : "FFMS2 n'est pas installé.";
        var t = ExtraToolsInstaller.TesseractStatus(CodecDir());
        _tessInfo.Text = t.Installed ? $"Tesseract {t.Version}\n{t.Location}" : "Tesseract n'est pas installé.";
    }

    private async Task UpdateFfmsAsync()
    {
        ReadControls();
        var dir = CodecDir();
        Busy(true, 0);
        try
        {
            var present = ExtraToolsInstaller.Ffms2Status(dir).Installed;
            var info = await ExtraToolsInstaller.CheckFfms2Async(dir, force: !present);
            if (info == null) { _ffmsInfo.Text += "\nFFMS2 est déjà à jour (ou aucune version publiée)."; return; }
            // La bibliothèque chargée ne peut pas être remplacée : on referme d'abord les sources ouvertes.
            PreviewGrabber.ResetFfms();
            await ExtraToolsInstaller.InstallFfms2Async(info, dir, new Progress<double>(p => Busy(true, p)));
            AppState.Settings.FfmpegDir = _s.FfmpegDir;
            AppState.ReloadExtraTools();
            RefreshExtraText();
            _ffmsInfo.Text += "\nFFMS2 " + info.Tag + " installé. La bibliothèque sera utilisée au prochain démarrage si elle était déjà chargée.";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Installation de FFMS2 impossible", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { Busy(false); }
    }

    private async Task UpdateTesseractAsync()
    {
        ReadControls();
        var dir = CodecDir();
        Busy(true, 0);
        try
        {
            if (ExtraToolsInstaller.TesseractStatus(dir).Installed && !await ExtraToolsInstaller.TesseractUpdateAvailableAsync(dir))
            { _tessInfo.Text += "\nTesseract est déjà à jour."; return; }
            await ExtraToolsInstaller.InstallTesseractAsync(dir, _s.OcrLanguages.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), new Progress<double>(p => Busy(true, p)));
            RefreshExtraText();
            _tessInfo.Text += "\nTesseract installé.";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Installation de Tesseract impossible", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { Busy(false); }
    }

    private async Task GetLanguagesAsync()
    {
        ReadControls();
        Busy(true, 0);
        try
        {
            await ExtraToolsInstaller.EnsureTessdataAsync(CodecDir(), _s.OcrLanguages.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), new Progress<double>(p => Busy(true, p)));
            RefreshExtraText();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Téléchargement des langues impossible", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { Busy(false); }
    }

    private string CodecDir() => string.IsNullOrWhiteSpace(_ffDir.Text) ? FfTools_DefaultDir() : _ffDir.Text.Trim();
    private static string FfTools_DefaultDir() => PlatFormAV.Core.Media.FfTools.DefaultCodecDir;

    private void Busy(bool on, double? p = null)
    {
        _prog.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (p.HasValue) _prog.Value = p.Value;
        _checkApp.IsEnabled = _updateFf.IsEnabled = _updateFfms.IsEnabled = _updateTess.IsEnabled = _getLangs.IsEnabled = !on;
    }

    private async Task CheckAppAsync()
    {
        ReadControls();
        Busy(true, 0);
        try
        {
            _pending = await AppUpdater.CheckAsync(_s.Repo);
            _appInfo.Text = _pending == null
                ? $"PlatFormAV v{AppUpdater.CurrentVersion()} — vous êtes à jour (ou aucune release n'est encore publiée sur {_s.Repo})."
                : $"PlatFormAV v{AppUpdater.CurrentVersion()} — la version {_pending.Version} est disponible.";
            _installApp.IsEnabled = _pending != null;
        }
        catch (Exception ex) { _appInfo.Text = "Recherche impossible : " + ex.Message; }
        finally { Busy(false); }
    }

    private async Task InstallAppAsync()
    {
        if (_pending == null) return;
        Busy(true, 0);
        try { await InstallAppUpdateAsync(_pending, p => Busy(true, p)); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Mise à jour impossible", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { Busy(false); }
    }

    /// <summary>Télécharge, vérifie (SHA-256), installe puis redémarre l'application.</summary>
    public static async Task InstallAppUpdateAsync(UpdateInfo info, Action<double> progress)
    {
        var zip = await AppUpdater.DownloadAsync(info, new Progress<double>(progress));
        var dir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        AppUpdater.Install(zip, dir);
        try { File.Delete(zip); } catch { }
        MessageBox.Show($"PlatFormAV {info.Version} est installé. L'application va redémarrer.", "Mise à jour", MessageBoxButton.OK, MessageBoxImage.Information);
        AppUpdater.Restart();
        Application.Current.Shutdown();
    }

    private async Task UpdateFfmpegAsync()
    {
        ReadControls();
        var dir = string.IsNullOrWhiteSpace(_s.FfmpegDir) ? PlatFormAV.Core.Media.FfTools.DefaultCodecDir : _s.FfmpegDir;
        Busy(true, 0);
        try
        {
            var installed = PlatFormAV.Core.Media.FfTools.Locate(string.IsNullOrWhiteSpace(_s.FfmpegDir) ? null : _s.FfmpegDir) != null;
            var info = await FfmpegUpdater.CheckAsync(dir, force: !installed);
            if (info == null) { _ffInfo.Text += "\nFFmpeg est déjà à jour."; return; }
            await FfmpegUpdater.InstallAsync(info, dir, new Progress<double>(p => Busy(true, p)));
            AppState.Settings.FfmpegDir = _s.FfmpegDir;
            AppState.ReloadTools();
            RefreshUpdateText();
            _ffInfo.Text += "\nFFmpeg mis à jour.";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Mise à jour de FFmpeg impossible", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { Busy(false); }
    }
}
