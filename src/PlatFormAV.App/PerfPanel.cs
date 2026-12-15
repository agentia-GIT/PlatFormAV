using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using PlatFormAV.Core.Models;
using PlatFormAV.Core.Perf;

namespace PlatFormAV.App;

/// <summary>Section « Performance » des réglages du projet : proxys, mémoire, disque et optimisation automatique.</summary>
public sealed class PerfPanel : ScrollViewer
{
    private readonly Project _p;
    private readonly Window _owner;
    private PerfSettings Perf => _p.Perf;
    private readonly List<Action> _refresh = new();
    private bool _loading;

    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    private readonly TextBlock _dirInfo = UiHelpers.Note("");
    private readonly TextBox _dir = new() { IsReadOnly = true, MinWidth = 330 };
    private readonly TextBlock _autoStatus = UiHelpers.Note("");
    private readonly Button _autoBtn = new() { Content = "⚡ Optimisation automatique", Padding = new Thickness(14, 6, 14, 6), Style = (Style)Application.Current.FindResource("PrimaryBtn") };
    private CancellationTokenSource? _cts;

    /// <summary>Déclenché à chaque réglage modifié (le projet doit être marqué comme modifié).</summary>
    public event Action? Changed;

    public PerfPanel(Project p, Window owner)
    {
        _p = p;
        _owner = owner;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        var root = new StackPanel { Margin = new Thickness(14, 12, 14, 12) };
        Content = root;

        root.Children.Add(_summary);
        _autoBtn.HorizontalAlignment = HorizontalAlignment.Left;
        _autoBtn.ToolTip = "Mesure le projet et cette machine (images extraites, décodage matériel, vitesse du disque) puis règle proxys, mémoire et cache. Vous voyez les changements avant de les appliquer.";
        _autoBtn.Click += async (_, _) => await AutoOptimizeAsync();
        root.Children.Add(_autoBtn);
        root.Children.Add(_autoStatus);

        // ── Proxys ──
        var g1 = UiHelpers.Group(root, "Proxys d'aperçu (copies très légères 360p — l'export utilise toujours les originaux)");
        var b1 = UiHelpers.Body(g1);
        var enable = new CheckBox { Content = "Utiliser les proxys pour l'aperçu", VerticalAlignment = VerticalAlignment.Center };
        UiHelpers.Row(b1, "Proxys", enable, "Quand un proxy existe, l'aperçu le lit à la place de la vidéo d'origine : déplacement de la tête de lecture instantané même sur du 4K ou du HEVC lourd. Les coupes, les images clés et l'export continuent d'utiliser les fichiers d'origine.");
        enable.Checked += (_, _) => { if (!_loading) { Perf.ProxyEnabled = true; Changed?.Invoke(); } };
        enable.Unchecked += (_, _) => { if (!_loading) { Perf.ProxyEnabled = false; Changed?.Invoke(); } };
        _refresh.Add(() => enable.IsChecked = Perf.ProxyEnabled);

        var mode = UiHelpers.Combo(("Compact — juste visionnable (le plus petit)", "compact"), ("Léger — GOP court, plus net", "light"), ("Instantané — image par image (gros fichiers)", "intra"));
        UiHelpers.Row(b1, "Type de proxy", mode, "Compact : qualité d'aperçu, quelques pour cent du poids de l'original. Instantané : chaque image est autonome, la tête de lecture saute sans délai (fichier plus gros). Léger : une image complète toutes les 12 images, nettement moins de disque, un peu moins réactif.");
        mode.SelectionChanged += (_, _) => { if (!_loading && mode.SelectedItem != null) { Perf.ProxyMode = UiHelpers.Value<string>(mode); Changed?.Invoke(); } };
        _refresh.Add(() => UiHelpers.Select(mode, Perf.ProxyMode));

        var height = UiHelpers.Combo(("270p (minuscule)", 270), ("360p (recommandé)", 360), ("540p (plus net)", 540), ("720p", 720));
        UiHelpers.Row(b1, "Définition du proxy", height, "Hauteur des proxys. 360p suffit pour voir l'image dans l'écran de contrôle ; chaque palier supérieur coûte environ 1,5 à 2 fois plus de disque. Changer la définition ne supprime pas les proxys existants : recréez-les pour l'appliquer.");
        height.SelectionChanged += (_, _) => { if (!_loading && height.SelectedItem != null) { Perf.ProxyHeight = UiHelpers.Value<int>(height); Changed?.Invoke(); } };
        _refresh.Add(() => UiHelpers.Select(height, Perf.ProxyHeight));

        var auto = new CheckBox { Content = "Créer le proxy à chaque import", VerticalAlignment = VerticalAlignment.Center };
        UiHelpers.Row(b1, "Création automatique", auto, "Décoché : les proxys se créent à la demande (clic droit sur un média, ou le bouton ci-dessous). Coché : chaque média importé est converti en arrière-plan, à basse priorité.");
        auto.Checked += (_, _) => { if (!_loading) { Perf.ProxyAuto = true; Changed?.Invoke(); } };
        auto.Unchecked += (_, _) => { if (!_loading) { Perf.ProxyAuto = false; Changed?.Invoke(); } };
        _refresh.Add(() => auto.IsChecked = Perf.ProxyAuto);

        AddSlider(b1, "Proxys créés en parallèle", 1, 3, 1, () => Perf.ProxyJobs, v => Perf.ProxyJobs = (int)v, v => $"{v:0}",
            "Nombre de proxys fabriqués en même temps. 1 laisse la machine réactive ; 2 à 3 vont plus vite si la carte graphique (NVENC) prend en charge l'encodage.");
        AddSlider(b1, "Cœurs laissés à l'application", 0, 8, 1, () => Perf.ReserveCores, v => Perf.ReserveCores = (int)v, v => $"{v:0}",
            "Nombre de cœurs processeur que la création des proxys ne doit pas utiliser (encodage logiciel x264), pour garder l'interface fluide.");

        var dirRow = new StackPanel { Orientation = Orientation.Horizontal };
        dirRow.Children.Add(_dir);
        UiHelpers.Row(b1, "Dossier des proxys", dirRow, "Emplacement des fichiers proxy. Préférez un SSD avec de la place libre : les proxys sont lus à chaque déplacement de la tête de lecture.");
        var btns = new WrapPanel { Margin = new Thickness(0, 4, 0, 2) };
        btns.Children.Add(Btn("Changer…", "Choisir un autre dossier (ou disque) pour les proxys. Si des proxys existent déjà, vous pouvez les y transférer.", OnChangeDir));
        btns.Children.Add(Btn("Rediriger…", "Pointer vers un dossier où les proxys se trouvent déjà (déplacés à la main, disque externe rebranché) : aucun fichier n'est copié, ceux retrouvés redeviennent utilisables.", OnRedirectDir));
        btns.Children.Add(Btn("Transférer…", "Déplacer tous les proxys existants vers un autre dossier ou disque (copie vérifiée, puis suppression de l'ancien emplacement).", OnTransferDir));
        b1.Children.Add(btns);
        b1.Children.Add(_dirInfo);
        var btns2 = new WrapPanel { Margin = new Thickness(0, 2, 0, 2) };
        btns2.Children.Add(Btn("Créer tous les proxys", "Met en file d'attente la création des proxys de toutes les sources vidéo du projet (arrière-plan, priorité basse).", OnCreateAll));
        btns2.Children.Add(Btn("Supprimer les proxys", "Efface les fichiers proxy de ce projet (les sources d'origine ne sont jamais touchées).", OnDeleteAll));
        b1.Children.Add(btns2);

        // ── Mémoire et aperçu ──
        var g2 = UiHelpers.Group(root, "Mémoire et aperçu");
        var b2 = UiHelpers.Body(g2);
        AddSlider(b2, "Cache d'images en mémoire (Mo)", 0, 4096, 64, () => Perf.FrameCacheMb, v => Perf.FrameCacheMb = (int)v, v => v < 1 ? "désactivé" : $"{v:0} Mo",
            "Les images déjà affichées sont gardées en mémoire : revenir sur une image ou faire un va-et-vient est instantané. Plus grand = plus d'images conservées, mais plus de RAM utilisée.");
        AddSlider(b2, "Aperçus calculés en même temps", 1, 6, 1, () => Perf.MaxPreviewJobs, v => Perf.MaxPreviewJobs = (int)v, v => $"{v:0}",
            "Limite le nombre de FFmpeg lancés pour l'aperçu quand plusieurs pistes vidéo sont superposées. Trop haut : le processeur sature, trop bas : l'aperçu des pistes multiples est plus lent.");
        var hw = UiHelpers.Combo(("Automatique (carte graphique si utile)", "auto"), ("Désactivé (processeur)", "none"));
        UiHelpers.Row(b2, "Décodage matériel de l'aperçu", hw, "Utilise la carte graphique pour décoder les originaux 4K/HEVC. Si le décodage matériel échoue sur cette machine, l'application revient au processeur automatiquement. Sans effet sur les proxys.");
        hw.SelectionChanged += (_, _) => { if (!_loading && hw.SelectedItem != null) { Perf.PreviewHwDecode = UiHelpers.Value<string>(hw); Changed?.Invoke(); } };
        _refresh.Add(() => UiHelpers.Select(hw, Perf.PreviewHwDecode));
        var dec = UiHelpers.Combo(("Automatique (FFMS2 si installé)", "auto"), ("FFmpeg uniquement", "ffmpeg"));
        UiHelpers.Row(b2, "Décodeur de l'aperçu (originaux)", dec, "FFMS2 garde la vidéo ouverte et un index sur disque : se déplacer dans un original est bien plus rapide qu'avec FFmpeg seul. Il s'installe depuis Paramètres → Outils complémentaires. Tant que l'index d'une vidéo n'est pas prêt, FFmpeg prend le relais.");
        dec.SelectionChanged += (_, _) => { if (!_loading && dec.SelectedItem != null) { Perf.PreviewDecoder = UiHelpers.Value<string>(dec); Changed?.Invoke(); } };
        _refresh.Add(() => UiHelpers.Select(dec, Perf.PreviewDecoder));
        var ph = UiHelpers.Combo(("270p (le plus rapide)", 270), ("360p (recommandé)", 360), ("540p", 540), ("720p", 720));
        UiHelpers.Row(b2, "Définition de l'aperçu", ph, "Hauteur des images extraites quand il n'y a pas de proxy. Plus petite = plus rapide. Le bouton « Original » sous l'aperçu affiche la pleine définition à la demande.");
        ph.SelectionChanged += (_, _) => { if (!_loading && ph.SelectedItem != null) { Perf.PreviewHeight = UiHelpers.Value<int>(ph); Changed?.Invoke(); } };
        _refresh.Add(() => UiHelpers.Select(ph, Perf.PreviewHeight));
        AddSlider(b2, "Profondeur d'annulation", 10, 300, 10, () => Perf.UndoDepth, v => Perf.UndoDepth = (int)v, v => $"{v:0} actions",
            "Nombre d'actions que « Annuler » peut remonter. Les états sont compressés ; sur un très gros projet, une profondeur plus faible économise de la mémoire.");

        // ── Disque ──
        var g3 = UiHelpers.Group(root, "Disque et fichiers temporaires");
        var b3 = UiHelpers.Body(g3);
        AddSlider(b3, "Plafond disque des proxys (Go)", 1, 500, 1, () => Perf.CacheMaxGb, v => Perf.CacheMaxGb = (int)v, v => $"{v:0} Go",
            "Taille maximale visée pour le dossier des proxys. L'application vous avertit quand elle est dépassée (rien n'est supprimé sans votre accord).");
        var tmp = new TextBox { MinWidth = 330, Text = Perf.TempDir };
        var tmpRow = new StackPanel { Orientation = Orientation.Horizontal };
        tmpRow.Children.Add(tmp);
        var tmpBrowse = new Button { Content = "…", Width = 32, Margin = new Thickness(6, 0, 0, 0) };
        tmpBrowse.Click += (_, _) =>
        {
            var d = new OpenFolderDialog { Title = "Dossier temporaire supplémentaire" };
            if (d.ShowDialog(_owner) == true) { tmp.Text = d.FolderName; }
        };
        tmpRow.Children.Add(tmpBrowse);
        UiHelpers.Row(b3, "Dossier temporaire de l'export", tmpRow, "Fichiers intermédiaires de l'export (segments, graphes de filtres). Choisissez un disque rapide et spacieux ; vide = dossier temporaire des paramètres de l'application.");
        tmp.LostFocus += (_, _) => { if (!_loading) { Perf.TempDir = tmp.Text.Trim(); Changed?.Invoke(); } };
        _refresh.Add(() => tmp.Text = Perf.TempDir);
        var btns3 = new WrapPanel { Margin = new Thickness(0, 4, 0, 2) };
        btns3.Children.Add(Btn("Vider le cache d'images", "Libère le cache d'images de l'aperçu en mémoire.", () => { PreviewGrabber.Cache.Clear(); UpdateInfo(); }));
        btns3.Children.Add(Btn("Oublier les index d'images clés", "Supprime les index d'images clés enregistrés sur disque ; ils seront recalculés à la demande.", () => { var n = KeyframeDisk.Purge(KeyframeDisk.DefaultDir); _dirInfo.Text = $"Index d'images clés supprimés ({n / 1024.0:0} Ko)."; }));
        b3.Children.Add(btns3);

        LoadAll();
    }

    public void LoadAll()
    {
        _loading = true;
        foreach (var r in _refresh) r();
        _loading = false;
        UpdateInfo();
    }

    private void UpdateInfo()
    {
        _dir.Text = string.IsNullOrWhiteSpace(Perf.ProxyDir) ? "(non défini — demandé à la première création)" : Perf.ProxyDir;
        var m = ProjectMetrics.Measure(_p);
        _summary.Text = $"Charge du projet : {m.LevelName}\n{m.Describe()}\nProxys prêts : {m.ProxiesReady} / {m.VideoSources} source(s) vidéo";
        if (string.IsNullOrWhiteSpace(Perf.ProxyDir)) { _dirInfo.Text = ""; return; }
        var used = ProxyBuilder.DirSize(Perf.ProxyDir) / 1073741824.0;
        var free = ProxyBuilder.FreeSpace(Perf.ProxyDir) / 1073741824.0;
        _dirInfo.Text = (FormattableString.Invariant($"Proxys : {used:0.00} Go utilisés · {free:0.0} Go libres sur le disque") + (used > Perf.CacheMaxGb ? " · ⚠ plafond dépassé" : ""))
            + $" · cache d'images : {PreviewGrabber.Cache.Bytes / 1048576} Mo ({PreviewGrabber.Cache.Count} images)";
    }

    private Button Btn(string text, string tip, Action a)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 6), Padding = new Thickness(10, 4, 10, 4), ToolTip = tip };
        b.Click += (_, _) => a();
        return b;
    }

    private void AddSlider(Panel parent, string label, double min, double max, double step, Func<double> get, Action<double> set, Func<double, string> fmt, string hint)
    {
        var sl = new Slider { Minimum = min, Maximum = max, TickFrequency = step, IsSnapToTickEnabled = true, SmallChange = step, LargeChange = step * 4, Width = 240, VerticalAlignment = VerticalAlignment.Center };
        var val = new TextBlock { Width = 100, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)Application.Current.FindResource("Muted") };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(sl);
        row.Children.Add(val);
        UiHelpers.Row(parent, label, row, hint);
        sl.ValueChanged += (_, _) =>
        {
            val.Text = fmt(sl.Value);
            if (_loading) return;
            set(sl.Value);
            Changed?.Invoke();
        };
        _refresh.Add(() => { sl.Value = Math.Clamp(get(), min, max); val.Text = fmt(sl.Value); });
    }

    // ───────────────────────── Dossier des proxys ─────────────────────────

    /// <summary>Demande le dossier des proxys s'il n'a jamais été confirmé. Renvoie faux si l'utilisateur annule.</summary>
    public static bool EnsureProxyDir(Window owner, Project p)
    {
        var perf = p.Perf;
        if (perf.ProxyDirConfirmed && !string.IsNullOrWhiteSpace(perf.ProxyDir)) return true;
        var suggestion = !string.IsNullOrWhiteSpace(perf.ProxyDir) ? perf.ProxyDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlatFormAV", "proxies");
        var src = p.Sources.FirstOrDefault(s => File.Exists(s.Path));
        var free = ProxyBuilder.FreeSpace(suggestion) / 1073741824.0;
        var msg = $"Où stocker les proxys de ce projet ?\n\nProposition : {suggestion}\n({free:0.0} Go libres sur ce disque)\n\n" +
                  "Oui : utiliser ce dossier.\nNon : choisir un autre dossier ou disque (un SSD est préférable).\nAnnuler : ne pas créer de proxy.";
        var r = MessageBox.Show(owner, msg, "Dossier des proxys", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (r == MessageBoxResult.Cancel) return false;
        if (r == MessageBoxResult.No)
        {
            var d = new OpenFolderDialog { Title = "Dossier des proxys", InitialDirectory = src != null ? Path.GetDirectoryName(src.Path) : null };
            if (d.ShowDialog(owner) != true) return false;
            suggestion = d.FolderName;
        }
        try { Directory.CreateDirectory(suggestion); }
        catch (Exception e) { MessageBox.Show(owner, "Dossier inaccessible :\n" + e.Message, "Proxys", MessageBoxButton.OK, MessageBoxImage.Warning); return false; }
        perf.ProxyDir = suggestion;
        perf.ProxyDirConfirmed = true;
        return true;
    }

    private string? PickFolder(string title)
    {
        var d = new OpenFolderDialog { Title = title, InitialDirectory = Directory.Exists(Perf.ProxyDir) ? Perf.ProxyDir : null };
        return d.ShowDialog(_owner) == true ? d.FolderName : null;
    }

    private void OnChangeDir()
    {
        var dir = PickFolder("Nouveau dossier des proxys");
        if (dir == null) return;
        if (Perf.Proxies.Count > 0 && !string.IsNullOrWhiteSpace(Perf.ProxyDir))
        {
            var r = MessageBox.Show(_owner, $"{Perf.Proxies.Count} proxy(s) existent dans l'ancien dossier.\n\nOui : les transférer vers le nouveau dossier.\nNon : changer de dossier sans les déplacer (ils seront à recréer).",
                "Changer le dossier", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel) return;
            if (r == MessageBoxResult.Yes) { _ = TransferAsync(dir); return; }
            Perf.Proxies.Clear();
        }
        Perf.ProxyDir = dir; Perf.ProxyDirConfirmed = true;
        Changed?.Invoke(); LoadAll();
    }

    private void OnRedirectDir()
    {
        var dir = PickFolder("Dossier où se trouvent déjà les proxys");
        if (dir == null) return;
        var n = ProxyBuilder.Redirect(Perf, dir);
        Changed?.Invoke(); LoadAll();
        _dirInfo.Text = $"Redirigé vers {dir} : {n} proxy(s) retrouvé(s)." + (n == 0 ? " Aucun fichier proxy correspondant." : "");
    }

    private void OnTransferDir()
    {
        var dir = PickFolder("Transférer les proxys vers…");
        if (dir != null) _ = TransferAsync(dir);
    }

    private async Task TransferAsync(string dir)
    {
        try
        {
            var need = ProxyBuilder.DirSize(Perf.ProxyDir);
            if (ProxyBuilder.FreeSpace(dir) < need + (500L << 20))
            { MessageBox.Show(_owner, "Pas assez de place libre sur le disque de destination.", "Transfert", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            _dirInfo.Text = "Transfert en cours…";
            var n = await ProxyBuilder.TransferAsync(Perf, dir, p => _dirInfo.Dispatcher.Invoke(() => _dirInfo.Text = $"Transfert en cours… {p:P0}"), CancellationToken.None);
            Changed?.Invoke(); LoadAll();
            _dirInfo.Text = $"{n} proxy(s) transféré(s) vers {dir}.";
        }
        catch (Exception e) { MessageBox.Show(_owner, "Transfert impossible :\n" + e.Message, "Transfert", MessageBoxButton.OK, MessageBoxImage.Warning); LoadAll(); }
    }

    private void OnCreateAll()
    {
        if (!PerfPanel.EnsureProxyDir(_owner, _p)) return;
        Perf.ProxyEnabled = true;
        foreach (var s in _p.Sources.Where(s => s.FirstVideo != null && File.Exists(s.Path))) AppState.Proxies.Enqueue(s);
        Changed?.Invoke(); LoadAll();
        _dirInfo.Text = "Création des proxys lancée en arrière-plan (suivi dans le panneau Médias).";
    }

    private void OnDeleteAll()
    {
        if (Perf.Proxies.Count == 0) { _dirInfo.Text = "Aucun proxy à supprimer."; return; }
        if (MessageBox.Show(_owner, $"Supprimer {Perf.Proxies.Count} proxy(s) ?\nLes sources d'origine ne sont pas touchées.", "Proxys", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        AppState.Proxies.CancelAll();
        var n = ProxyBuilder.DeleteAll(Perf);
        Changed?.Invoke(); LoadAll();
        _dirInfo.Text = $"{n} fichier(s) supprimé(s).";
    }

    // ───────────────────────── Optimisation automatique ─────────────────────────

    public async Task AutoOptimizeAsync()
    {
        if (AppState.Tools == null) { _autoStatus.Text = "FFmpeg est requis pour mesurer."; return; }
        _autoBtn.IsEnabled = false;
        _cts = new CancellationTokenSource();
        try
        {
            _autoStatus.Text = "Analyse du projet…";
            var m = ProjectMetrics.Measure(_p);
            var proxyDir = Perf.ProxyDir;
            var home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(proxyDir))
            {
                _autoStatus.Text = "Test des disques…";
                var cands = new List<string> { Path.Combine(home, "PlatFormAV", "proxies"), AppState.Settings.TempDir, Path.Combine(Path.GetTempPath(), "PlatFormAV_proxies") };
                var first = _p.Sources.FirstOrDefault(s => File.Exists(s.Path));
                if (first != null) cands.Add(Path.Combine(Path.GetDirectoryName(first.Path)!, "PlatFormAV_proxies"));
                var need = (long)(Math.Max(1, m.SourceHours) * 4e9);
                var best = await PerfAdvisor.BestFolderAsync(cands, need, _cts.Token);
                proxyDir = best.Dir;
            }
            _autoStatus.Text = "Mesure de l'aperçu (original, décodage matériel)…";
            var bench = await PerfAdvisor.BenchmarkAsync(AppState.Tools, _p, proxyDir, _cts.Token);
            var rec = PerfAdvisor.Recommend(_p, m, AppState.Hardware, bench, proxyDir);

            var sb = new System.Text.StringBuilder();
            sb.AppendLine(rec.Summary).AppendLine();
            if (bench.GrabMsOriginal > 0)
            {
                sb.AppendLine(FormattableString.Invariant($"Mesure : image d'aperçu en {bench.GrabMsOriginal:0} ms depuis l'original") +
                    (bench.GrabMsHw > 0 ? FormattableString.Invariant($", {bench.GrabMsHw:0} ms avec décodage matériel") : ", décodage matériel indisponible") +
                    (bench.GrabMsProxy > 0 ? FormattableString.Invariant($", {bench.GrabMsProxy:0} ms depuis le proxy") : "") + ".");
                if (bench.WriteMbPerSec > 0) sb.AppendLine(FormattableString.Invariant($"Disque des proxys : environ {bench.WriteMbPerSec:0} Mo/s en écriture."));
                sb.AppendLine();
            }
            foreach (var c in rec.Changes) sb.AppendLine("• " + c);
            if (rec.Changes.Count == 0) sb.AppendLine("Aucun changement nécessaire.");
            else sb.AppendLine().AppendLine("Appliquer ces réglages ?");
            if (rec.Changes.Count == 0) { _autoStatus.Text = rec.Summary; MessageBox.Show(_owner, sb.ToString(), "Optimisation automatique", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            if (MessageBox.Show(_owner, sb.ToString(), "Optimisation automatique", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            { _autoStatus.Text = "Réglages inchangés."; return; }
            PerfAdvisor.Apply(Perf, rec.Settings);
            Perf.LastAdvisedLevel = m.Level;
            Changed?.Invoke(); LoadAll();
            _autoStatus.Text = $"{rec.Changes.Count} réglage(s) appliqué(s).";
            var todo = _p.Sources.Where(s => s.FirstVideo != null && File.Exists(s.Path) && ProxyBuilder.PathIfValid(Perf, s) == null).ToList();
            if (rec.WantProxies && Perf.ProxyEnabled && todo.Count > 0 && !string.IsNullOrWhiteSpace(Perf.ProxyDir)
                && MessageBox.Show(_owner, $"Créer maintenant les proxys de {todo.Count} source(s) vidéo en arrière-plan ?", "Proxys", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                foreach (var s in todo) AppState.Proxies.Enqueue(s);
                _autoStatus.Text += " Création des proxys lancée.";
            }
        }
        catch (OperationCanceledException) { _autoStatus.Text = "Annulé."; }
        catch (Exception e) { _autoStatus.Text = "Optimisation impossible : " + e.Message; }
        finally { _autoBtn.IsEnabled = true; }
    }

    public void CancelWork() => _cts?.Cancel();
}
