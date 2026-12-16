using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using PlatFormAV.Core.Editing;
using PlatFormAV.Core.Export;
using PlatFormAV.Core.Hardware;
using PlatFormAV.Core.Media;
using PlatFormAV.Core.Models;
using PlatFormAV.Core.Perf;
using PlatFormAV.Core.Settings;
using PlatFormAV.Core.Tools;
using PlatFormAV.Core.Update;

namespace PlatFormAV.App;

public partial class MainWindow : Window
{
    private string? _projectPath;
    private bool _dirty;
    private CancellationTokenSource? _previewCts;
    private bool _syncingScroll;

    private Project Project => AppState.Project;

    // Retours écran : un moniteur par piste vidéo active, plus la composition (« Sortie ») en mode recompression.
    private sealed class Monitor
    {
        public PreviewStage View { get; } = new();
        public Grid Root { get; } = new() { Margin = new Thickness(4) };
        public TextBlock Label { get; } = new() { FontSize = 11, Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Muted") };
        public Monitor()
        {
            Root.Children.Add(View);
            var chip = new Border
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(170, 8, 10, 15)),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 2, 8, 3), Margin = new Thickness(10),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
                Child = Label,
            };
            Root.Children.Add(chip);
        }
    }
    private readonly List<Monitor> _monitors = new();
    private readonly Monitor _output = new();
    private PreviewStage Stage => _output.View;
    private string _hostSignature = "";

    public MainWindow()
    {
        InitializeComponent();
        Timeline.Project = Project;
        Timeline.Keyframes = (s, i) => AppState.TryKeyframes(s, i);
        Timeline.EditBegin += () => AppState.Undo.Capture(Project);
        Timeline.EditCommitted += () => { MarkDirty(); AfterEdit(); };
        Timeline.TrackRemoveRequested += OnTrackRemove;
        Timeline.PlayheadMoved += _ => { UpdateTime(); SchedulePreview(); };
        Timeline.SelectionChanged += () => { UpdateStatus(); SyncStageSelection(); UpdateInspector(); };
        Stage.Project = Project;
        Stage.TransformBegin += () => AppState.Undo.Capture(Project);
        Stage.TransformChanged += () => { MarkDirty(); var c = Stage.SelectedClipId == null ? null : Project.FindClip(Stage.SelectedClipId); if (c != null) SetStatus($"{c.Name} · position {c.PosX:P0} / {c.PosY:P0} · taille {c.Scale:P0}"); };
        Stage.TransformCommitted += () => { MarkDirty(); UndoBtn.IsEnabled = StripUndo.IsEnabled = AppState.Undo.CanUndo; RedoBtn.IsEnabled = StripRedo.IsEnabled = AppState.Undo.CanRedo; };
        Stage.ClipPicked += id => Timeline.SelectOnly(new[] { id });
        Stage.LockedEditAttempt += () => SetStatus("Activez « Recompression » (sous l'aperçu) pour déplacer ou redimensionner les vidéos : sans recompression, les flux sont copiés tels quels.");
        Timeline.ViewChanged += SyncScrollBar;
        Timeline.SizeChanged += (_, _) => SyncScrollBar();
        AppState.KeyframesChanged += () => Timeline.Refresh();
        AppState.ApplyPerf();
        AppState.Proxies.Changed += OnProxyChanged;
        VersionText.Text = "v" + AppUpdater.CurrentVersion();
        UpdateTitle();
        UpdateTime();
    }

    // ───────────────────────── Démarrage ─────────────────────────

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        AppState.ReloadTools();
        if (AppState.Tools == null)
        {
            var r = MessageBox.Show(this,
                "FFmpeg est introuvable (dossier « codec » à côté de l'application).\n\n" +
                "Le télécharger maintenant depuis GitHub (BtbN/FFmpeg-Builds, ≈ 150 Mo, somme SHA-256 vérifiée) ?",
                "PlatFormAV", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r == MessageBoxResult.Yes) await InstallFfmpegAsync();
        }

        if (AppState.Tools != null)
        {
            SetStatus("Détection du matériel…");
            try
            {
                AppState.Hardware = await HardwareProbe.DetectAsync(AppState.Tools);
                if (AppState.FirstRun)
                {
                    SettingsOptimizer.Apply(AppState.Settings, AppState.Hardware, OptimizationProfile.Balanced);
                    AppState.Save();
                }
                var hw = AppState.Hardware;
                SetStatus($"Prêt · FFmpeg {AppState.Tools.Version} · {hw.LogicalCores} threads · {hw.TotalRamMb / 1024.0:0.#} Go RAM"
                          + (hw.PrimaryGpu != null ? $" · {hw.PrimaryGpu.Name}" : ""));
            }
            catch (Exception ex) { SetStatus("Détection du matériel impossible : " + ex.Message); }
        }
        else SetStatus("FFmpeg absent : ouvrez ⚙ > Mises à jour pour l'installer.");

        if (AppState.Settings.AutoCheckUpdates) { _ = CheckAppUpdateAsync(); _ = CheckExtraToolsAsync(); }
    }

    /// <summary>Signale (sans interrompre) qu'une mise à jour de FFMS2 ou de Tesseract est disponible, s'ils sont installés.</summary>
    private async Task CheckExtraToolsAsync()
    {
        try
        {
            var dir = AppState.CodecDir;
            var notes = new List<string>();
            if (ExtraToolsInstaller.Ffms2Status(dir).Installed && await ExtraToolsInstaller.CheckFfms2Async(dir, false) != null) notes.Add("FFMS2");
            if (ExtraToolsInstaller.TesseractStatus(dir).Installed && await ExtraToolsInstaller.TesseractUpdateAvailableAsync(dir)) notes.Add("Tesseract");
            if (notes.Count > 0) SetStatus($"Mise à jour disponible : {string.Join(" et ", notes)} (Paramètres › Outils complémentaires).");
        }
        catch { /* hors ligne : silence */ }
    }

    private bool _ocrBusy;

    /// <summary>Reconnaissance du texte des sous-titres image du média sélectionné ; chaque flux donne un fichier SRT importé au chutier.</summary>
    private async void OnBinOcr(object sender, RoutedEventArgs e)
    {
        if (BinList.SelectedItem is not MediaSource src) return;
        if (_ocrBusy) { SetStatus("Une reconnaissance de texte est déjà en cours."); return; }
        if (AppState.Tools == null) { SetStatus("FFmpeg est requis (⚙ > Mises à jour)."); return; }
        if (src.Missing) { SetStatus("Fichier introuvable : clic droit › « Rechercher le fichier… »."); return; }
        var bitmaps = src.Streams.Where(s => s.IsBitmapSubtitle).ToList();
        if (bitmaps.Count == 0) { SetStatus("Ce média ne contient pas de sous-titres image."); return; }
        if (ExtraTools.FindTesseract(AppState.CodecDir) == null)
        {
            var r = MessageBox.Show(this, "Tesseract n'est pas installé.\n\nL'ouvrir dans les Paramètres › Outils complémentaires pour l'installer ?",
                "OCR des sous-titres", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r == MessageBoxResult.Yes) OnSettings(this, new RoutedEventArgs());
            return;
        }
        _ocrBusy = true;
        var done = 0;
        try
        {
            foreach (var st in bitmaps)
            {
                var label = $"flux {st.Index}" + (st.Language.Length > 0 ? $" [{st.Language}]" : "");
                var name = Path.GetFileNameWithoutExtension(src.Path) + $".{(st.Language.Length > 0 ? st.Language : "sub")}.{st.Index}.srt";
                var dir = Path.GetDirectoryName(src.Path)!;
                var outPath = Path.Combine(dir, name);
                try { using (File.Create(outPath)) { } File.Delete(outPath); }
                catch
                {
                    dir = Path.Combine(Path.GetDirectoryName(KeyframeDisk.DefaultDir) ?? Path.GetTempPath(), "ocr");
                    Directory.CreateDirectory(dir);
                    outPath = Path.Combine(dir, name);
                }
                var prog = new Progress<double>(p => ShowProgress(p, $"OCR des sous-titres ({label})…"));
                SetStatus($"OCR des sous-titres ({label}) : dessin des images puis lecture, cela peut durer plusieurs minutes…");
                var res = await SubtitleOcr.RunAsync(AppState.Tools, AppState.CodecDir, src, st.Index, outPath, st.Language, prog);
                SetStatus($"{res.CueCount} sous-titre(s) lus ({label}, langue {res.Language}).");
                await ImportAsync(new[] { outPath });
                var imported = Project.Sources.FirstOrDefault(s => string.Equals(s.Path, outPath, StringComparison.OrdinalIgnoreCase));
                var first = imported?.Streams.FirstOrDefault(s => s.Kind == TrackKind.Subtitle);
                if (first != null && first.Language.Length == 0) first.Language = st.Language;
                done++;
            }
            AfterEdit();
            SetStatus($"OCR terminé : {done} fichier(s) SRT ajouté(s) au chutier. Glissez-les sur la table de montage.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "OCR des sous-titres impossible", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _ocrBusy = false; ShowProgress(null, ""); }
    }

    private async Task CheckAppUpdateAsync()
    {
        try
        {
            var info = await AppUpdater.CheckAsync(AppState.Settings.Repo);
            if (info == null) return;
            var r = MessageBox.Show(this,
                $"La version {info.Version} de PlatFormAV est disponible (vous avez {AppUpdater.CurrentVersion()}).\n\nL'installer maintenant ? L'application redémarrera.",
                "Mise à jour", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (r != MessageBoxResult.Yes) return;
            if (_dirty && !ConfirmDiscard()) return;
            await SettingsWindow.InstallAppUpdateAsync(info, p => ShowProgress(p, "Téléchargement de la mise à jour…"));
        }
        catch { /* pas de réseau ou aucune release : on ignore en silence au démarrage */ }
        finally { ShowProgress(null, ""); }
    }

    private async Task InstallFfmpegAsync()
    {
        try
        {
            SetStatus("Recherche de FFmpeg…");
            var info = await FfmpegUpdater.CheckAsync(AppState.CodecDir, force: true);
            if (info == null) { SetStatus("Aucune release FFmpeg trouvée."); return; }
            await FfmpegUpdater.InstallAsync(info, AppState.CodecDir, new Progress<double>(p => ShowProgress(p, "Téléchargement de FFmpeg…")));
            AppState.ReloadTools();
            SetStatus(AppState.Tools != null ? "FFmpeg installé." : "FFmpeg installé mais introuvable.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Installation de FFmpeg impossible :\n" + ex.Message, "PlatFormAV", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { ShowProgress(null, ""); }
    }

    // ───────────────────────── Projet ─────────────────────────

    private void MarkDirty() { _dirty = true; UpdateTitle(); }

    private void UpdateTitle() =>
        Title = $"PlatFormAV — {(string.IsNullOrEmpty(_projectPath) ? Project.Name : Path.GetFileNameWithoutExtension(_projectPath))}{(_dirty ? " *" : "")}";

    private bool ConfirmDiscard() =>
        MessageBox.Show(this, "Le projet a des modifications non enregistrées. Continuer sans enregistrer ?", "PlatFormAV",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_dirty && !ConfirmDiscard()) { e.Cancel = true; return; }
        AppState.Proxies.CancelAll();
    }

    private void OnOpenProject(object sender, RoutedEventArgs e)
    {
        if (_dirty && !ConfirmDiscard()) return;
        var dlg = new OpenFileDialog { Filter = "Projet PlatFormAV (*.pfav)|*.pfav", InitialDirectory = AppState.Settings.LastProjectDir };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var p = Project.FromJson(File.ReadAllText(dlg.FileName));
            var missing = p.Sources.Where(s => !File.Exists(s.Path)).Select(s => s.FileName).ToList();
            AppState.Project = p;
            AppState.Undo.Clear();
            AppState.Proxies.CancelAll();
            _proxyReadyNotified.Clear();
            Timeline.Project = p;
            _projectPath = dlg.FileName;
            _dirty = false;
            AppState.Settings.LastProjectDir = Path.GetDirectoryName(dlg.FileName) ?? "";
            AppState.Save();
            Timeline.SelectOnly(Array.Empty<string>());
            AfterEdit();
            Timeline.FitToProject();
            if (missing.Count > 0 &&
                MessageBox.Show(this, "Sources introuvables :\n" + string.Join("\n", missing) + "\n\nLes rechercher dans un dossier maintenant ?",
                    "PlatFormAV", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                _ = RelinkFromFolderAsync();
        }
        catch (Exception ex) { MessageBox.Show(this, "Projet illisible : " + ex.Message, "PlatFormAV", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void OnSaveProject(object sender, RoutedEventArgs e) => SaveProject(false);

    private bool SaveProject(bool saveAs)
    {
        var path = _projectPath;
        if (saveAs || string.IsNullOrEmpty(path))
        {
            var dlg = new SaveFileDialog { Filter = "Projet PlatFormAV (*.pfav)|*.pfav", FileName = Project.Name, InitialDirectory = AppState.Settings.LastProjectDir };
            if (dlg.ShowDialog(this) != true) return false;
            path = dlg.FileName;
        }
        try
        {
            Project.Name = Path.GetFileNameWithoutExtension(path);
            File.WriteAllText(path, Project.ToJson());
            _projectPath = path;
            _dirty = false;
            AppState.Settings.LastProjectDir = Path.GetDirectoryName(path) ?? "";
            AppState.Save();
            UpdateTitle();
            SetStatus("Projet enregistré : " + path);
            return true;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Enregistrement impossible", MessageBoxButton.OK, MessageBoxImage.Error); return false; }
    }

    // ───────────────────────── Import ─────────────────────────

    private async void OnImport(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "Importer des médias", Filter = "Tous les fichiers (*.*)|*.*" };
        if (dlg.ShowDialog(this) == true) await ImportAsync(dlg.FileNames);
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) await ImportAsync(files);
    }

    private async Task ImportAsync(IEnumerable<string> files)
    {
        if (AppState.Tools == null)
        {
            MessageBox.Show(this, "FFmpeg est requis. Ouvrez ⚙ > Mises à jour pour l'installer.", "PlatFormAV", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var added = 0;
        foreach (var f in files)
        {
            try
            {
                SetStatus("Analyse de " + Path.GetFileName(f) + "…");
                var src = await MediaProbe.ProbeAsync(AppState.Tools, f);
                if (src.Streams.Count == 0) { SetStatus("Aucun flux audio/vidéo dans " + Path.GetFileName(f)); continue; }
                var existing = Project.Sources.FirstOrDefault(s => string.Equals(s.Path, f, StringComparison.OrdinalIgnoreCase));
                if (existing != null) src = existing;
                if (existing == null)
                {
                    AppState.Undo.Capture(Project);
                    Project.Sources.Add(src);
                    added++;
                    MarkDirty();
                }
                foreach (var v in src.Streams.Where(s => s.Kind == TrackKind.Video)) _ = AppState.TryKeyframes(src, v.Index);
                if (Project.Perf is { ProxyEnabled: true, ProxyAuto: true, ProxyDirConfirmed: true } && src.FirstVideo != null) AppState.Proxies.Enqueue(src);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Import de « {Path.GetFileName(f)} » impossible :\n{ex.Message}", "PlatFormAV", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        AfterEdit();
        SetStatus($"{added} média(s) ajouté(s) au chutier ({Project.Sources.Count} au total). Glissez-les sur la table de montage ou double-cliquez pour choisir les pistes.");
    }

    private void OnBinDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (BinList.SelectedItem is not MediaSource src) return;
        AddSourceToTimeline(src, Timeline.Playhead);
    }

    /// <summary>Pose un média du chutier sur la table de montage ; propose le choix des pistes audio et sous-titres s'il y en a.</summary>
    private void AddSourceToTimeline(MediaSource src, double at)
    {
        if (src.Missing) { SetStatus("Fichier introuvable : clic droit › « Rechercher le fichier… »."); return; }
        ISet<int>? chosen = null;
        var audio = src.Streams.Count(s => s.Kind == TrackKind.Audio);
        var subs = src.Streams.Count(s => s.Kind == TrackKind.Subtitle);
        if (audio > 1 || subs > 0)
        {
            var dlg = new StreamPickerWindow(src) { Owner = this };
            if (dlg.ShowDialog() != true) return;
            chosen = dlg.Selected;
        }
        var wasEmpty = Project.Duration <= 0;
        AppState.Undo.Capture(Project);
        var created = TimelineEditor.AddSource(Project, src, Math.Max(0, at), chosen);
        if (created.Count == 0) { AppState.Undo.DropLast(); SetStatus("Aucune piste ajoutée."); return; }
        MarkDirty();
        AfterEdit();
        if (wasEmpty) Timeline.FitToProject();
        Timeline.SelectOnly(created.Select(c => c.Id));
        SetStatus($"« {src.FileName} » ajouté : {created.Count} piste(s).");
    }

    private Point _binDragStart;

    private void OnBinMouseDown(object sender, MouseButtonEventArgs e) => _binDragStart = e.GetPosition(null);

    private void OnBinMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || BinList.SelectedItem is not MediaSource src) return;
        var p = e.GetPosition(null);
        if (Math.Abs(p.X - _binDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(p.Y - _binDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        // Seul un clic sur un élément (pas sur la barre de défilement) lance le glisser.
        var dep = e.OriginalSource as DependencyObject;
        while (dep != null && dep is not ListBoxItem && dep is not System.Windows.Controls.Primitives.ScrollBar) dep = System.Windows.Media.VisualTreeHelper.GetParent(dep);
        if (dep is not ListBoxItem) return;
        DragDrop.DoDragDrop(BinList, new DataObject("PFAVSource", src.Id), DragDropEffects.Copy);
    }

    private void OnTimelineDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent("PFAVSource")) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnTimelineDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent("PFAVSource")) return;
        e.Handled = true;
        var src = Project.Source((string)e.Data.GetData("PFAVSource")!);
        if (src == null) return;
        var t = Math.Max(0, Timeline.XToTime(e.GetPosition(Timeline).X));
        AddSourceToTimeline(src, t);
    }

    // ───────────────────────── Édition ─────────────────────────

    private void AfterEdit()
    {
        Stage.Project = Project;
        Stage.Editable = Project.Recompress;
        RecompressBtn.IsChecked = Project.Recompress;
        Timeline.Fps = Fps();
        RefreshProxyInfo();
        BinList.ItemsSource = null;
        BinList.ItemsSource = Project.Sources;
        CheckPerfLevel();
        Timeline.Refresh();
        SyncScrollBar();
        UpdateStatus();
        UpdateInspector();
        UpdateTime();
        SchedulePreview();
        UndoBtn.IsEnabled = StripUndo.IsEnabled = AppState.Undo.CanUndo;
        RedoBtn.IsEnabled = StripRedo.IsEnabled = AppState.Undo.CanRedo;
        Dispatcher.BeginInvoke(new Action(ProposeRecompressionIfNeeded), System.Windows.Threading.DispatcherPriority.Background);
    }

    private string _mismatchAsked = "";

    /// <summary>Formats différents sur une même piste : la copie des flux ne peut pas les enchaîner, on propose la recompression.</summary>
    private void ProposeRecompressionIfNeeded()
    {
        var mm = ExportPlanner.FormatMismatches(Project);
        var key = string.Join("|", mm);
        if (mm.Count == 0 || Project.Recompress) { if (mm.Count == 0) _mismatchAsked = ""; return; }
        if (key == _mismatchAsked) return;
        _mismatchAsked = key;
        var r = MessageBox.Show(this,
            "Ces éléments exigent la recompression :\n\n" + string.Join("\n", mm) +
            "\n\nSans recompression, le passage d'une vidéo à l'autre est altéré et les vitesses sont ignorées.\n" +
            "Activer le mode recompression (export x265, formats harmonisés) ?",
            "Recompression nécessaire", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (r != MessageBoxResult.Yes) return;
        Project.Recompress = true;
        MarkDirty();
        AfterEdit();
        SetStatus("Mode recompression activé : les sources seront harmonisées à l'export.");
    }

    private void OnTrackRemove(Track t)
    {
        if (!TimelineEditor.CanRemoveTrack(Project, t)) return;
        if (t.Clips.Count > 0 &&
            MessageBox.Show(this, $"Supprimer la piste {t.Name} et ses {t.Clips.Count} clip(s) ?", "Supprimer la piste",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        AppState.Undo.Capture(Project);
        var name = t.Name;
        TimelineEditor.RemoveTrack(Project, t);
        Timeline.SelectOnly(Array.Empty<string>());
        MarkDirty();
        AfterEdit();
        SetStatus($"Piste {name} supprimée (Ctrl+Z pour annuler).");
    }

    private void OnMainMenu(object sender, RoutedEventArgs e)
    {
        MainMenu.PlacementTarget = MenuBtn;
        MenuUndo.IsEnabled = StripUndo.IsEnabled = AppState.Undo.CanUndo;
        MenuRedo.IsEnabled = StripRedo.IsEnabled = AppState.Undo.CanRedo;
        MainMenu.IsOpen = true;
    }

    private void OnUndo(object sender, RoutedEventArgs e)
    {
        if (!AppState.Undo.Undo(Project)) return;
        Timeline.SelectOnly(Array.Empty<string>());
        MarkDirty();
        AfterEdit();
    }

    private void OnRedo(object sender, RoutedEventArgs e)
    {
        if (!AppState.Undo.Redo(Project)) return;
        Timeline.SelectOnly(Array.Empty<string>());
        MarkDirty();
        AfterEdit();
    }

    private void OnSplit(object sender, RoutedEventArgs e)
    {
        // La coupe est faite exactement à la tête de lecture. L'alignement sur les images clés ne concerne
        // que l'export sans recompression (il est signalé à l'export, et indiqué ici dans la barre d'état).
        var t = Timeline.Playhead;
        AppState.Undo.Capture(Project);
        var rights = TimelineEditor.Split(Project, t, Timeline.Selection.ToList());
        if (rights.Count == 0)
        {
            AppState.Undo.DropLast();
            SetStatus("Rien à couper à cet endroit (placez la tête de lecture à l'intérieur d'un clip).");
            return;
        }
        Timeline.SetPlayhead(t);
        MarkDirty();
        AfterEdit();

        var msg = $"Coupé à {Fmt.Timecode(t, Fps())}";
        if (!Project.Recompress)
        {
            var (clip, src) = TopVideoAt(t + 1e-4);
            if (clip != null && src != null && AppState.TryKeyframes(src, clip.StreamIndex) is { } ki && ki.Times.Length > 0)
            {
                var k = ki.PrevAtOrBefore(clip.SrcAt(t));
                var kt = clip.TlAt(k);
                if (t - kt > 0.02) msg += $" · à l'export sans recompression, ce point recule à l'image clé {Fmt.Timecode(kt, Fps())}";
            }
        }
        SetStatus(msg);
    }

    private void OnDelete(object sender, RoutedEventArgs e) => DeleteSelection(false);
    private void OnRippleDelete(object sender, RoutedEventArgs e) => DeleteSelection(true);

    private void DeleteSelection(bool ripple)
    {
        if (Timeline.Selection.Count == 0) { SetStatus("Sélectionnez d'abord un clip."); return; }
        AppState.Undo.Capture(Project);
        TimelineEditor.Delete(Project, Timeline.Selection.ToList(), ripple);
        Timeline.SelectOnly(Array.Empty<string>());
        MarkDirty();
        AfterEdit();
    }

    private void OnToggleLink(object sender, RoutedEventArgs e)
    {
        var sel = Timeline.Selection.ToList();
        if (sel.Count == 0) return;
        AppState.Undo.Capture(Project);
        var groups = Project.AllClips.Where(c => sel.Contains(c.Id)).Select(c => c.GroupId).Distinct().Count();
        if (sel.Count > 1 && groups > 1) { TimelineEditor.Link(Project, sel); SetStatus("Clips liés."); }
        else
        {
            var all = TimelineEditor.WithLinked(Project, sel).ToList();
            TimelineEditor.Unlink(Project, all);
            SetStatus("Clips déliés : chaque clip se déplace et se coupe séparément.");
        }
        MarkDirty();
        AfterEdit();
    }

    private void OnAddVideoTrack(object sender, RoutedEventArgs e) { AppState.Undo.Capture(Project); TimelineEditor.AddTrack(Project, TrackKind.Video); MarkDirty(); AfterEdit(); }
    private void OnAddSubTrack(object sender, RoutedEventArgs e) { AppState.Undo.Capture(Project); TimelineEditor.AddTrack(Project, TrackKind.Subtitle); MarkDirty(); AfterEdit(); }
    private void OnAddAudioTrack(object sender, RoutedEventArgs e) { AppState.Undo.Capture(Project); TimelineEditor.AddTrack(Project, TrackKind.Audio); MarkDirty(); AfterEdit(); }

    private void OnGain(object sender, RoutedEventArgs e)
    {
        var clips = Project.AllClips.Where(c => Timeline.Selection.Contains(c.Id) && Project.TrackOf(c)?.Kind == TrackKind.Audio).ToList();
        if (clips.Count == 0) { SetStatus("Sélectionnez un clip audio."); return; }
        var dlg = new InputDialog("Gain audio", "Gain en dB (ex. 3 ou -6). Un gain non nul impose un ré-encodage audio à l'export x265.",
            clips[0].GainDb.ToString("0.##", CultureInfo.InvariantCulture)) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (!double.TryParse(dlg.Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var db) || Math.Abs(db) > 40)
        { MessageBox.Show(this, "Valeur invalide (−40 à +40 dB).", "Gain", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        AppState.Undo.Capture(Project);
        foreach (var c in clips) c.GainDb = db;
        MarkDirty();
        AfterEdit();
    }

    // ───────────────────────── Inspecteur du clip ─────────────────────────

    private string? _inspClip;
    private bool _inspBusy;

    private void UpdateInspector()
    {
        _inspBusy = true;
        try
        {
            var clips = Timeline.Selection.Select(id => Project.FindClip(id)).Where(c => c != null).Select(c => c!).ToList();
            var c = clips.FirstOrDefault();
            _inspClip = c?.Id;
            InspPanel.IsEnabled = c != null;
            if (c == null)
            {
                InspName.Text = "Aucun clip sélectionné — cliquez un morceau de la table de montage";
                InspStart.Text = InspLen.Text = InspEnd.Text = InspSpeed.Text = "";
                return;
            }
            var track = Project.TrackOf(c);
            InspName.Text = $"{c.Name}  ·  {track?.Name}" + (clips.Count > 1 ? $"  (+{clips.Count - 1} autre(s))" : "");
            InspName.Foreground = (System.Windows.Media.Brush)FindResource("Fg");
            var fps = Fps();
            if (!InspStart.IsKeyboardFocused) InspStart.Text = Fmt.Timecode(c.TimelineStart, fps);
            if (!InspLen.IsKeyboardFocused) InspLen.Text = Fmt.Timecode(c.Length, fps);
            if (!InspEnd.IsKeyboardFocused) InspEnd.Text = Fmt.Timecode(c.End, fps);
            if (!InspSpeed.IsKeyboardFocused) InspSpeed.Text = (c.Speed * 100).ToString("0.##", CultureInfo.InvariantCulture) + " %";
        }
        finally { _inspBusy = false; }
    }

    private void OnInspKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { CommitInspector((TextBox)sender); e.Handled = true; Keyboard.ClearFocus(); Timeline.Focus(); }
        else if (e.Key == Key.Escape) { UpdateInspector(); e.Handled = true; Timeline.Focus(); }
    }

    private void OnInspLostFocus(object sender, RoutedEventArgs e) { if (!_inspBusy) CommitInspector((TextBox)sender); }

    private void OnInspectDuration(object sender, RoutedEventArgs e) { InspLen.Focus(); InspLen.SelectAll(); }

    private void CommitInspector(TextBox box)
    {
        var c = Project.FindClip(_inspClip ?? "");
        if (c == null || _inspBusy) return;
        var fps = Fps();
        var tag = (string)box.Tag;
        if (tag == "speed")
        {
            var txt = box.Text.Trim().TrimEnd('%', 'x', 'X').Replace(',', '.');
            if (!double.TryParse(txt, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct) || pct <= 0)
            { SetStatus("Vitesse invalide : saisissez un pourcentage (50 = ralenti ×0,5, 200 = accéléré ×2)."); UpdateInspector(); return; }
            if (Math.Abs(pct / 100 - c.Speed) < 1e-4) { UpdateInspector(); return; }
            AppState.Undo.Capture(Project);
            var rs = TimelineEditor.SetClipSpeed(Project, c, pct / 100, out var smsg);
            if (rs != TimelineEditor.TimingResult.Changed) AppState.Undo.DropLast(); else MarkDirty();
            AfterEdit();
            SetStatus(rs == TimelineEditor.TimingResult.Changed ? (smsg.Length > 0 ? smsg : $"Vitesse ×{c.Speed:0.###} : durée {Fmt.Timecode(c.Length, fps)}.") : smsg);
            return;
        }
        var current = tag == "start" ? c.TimelineStart : tag == "len" ? c.Length : c.End;
        if (!Fmt.TryParseTimecode(box.Text, fps, out var v)) { SetStatus("Valeur invalide : saisissez hh:mm:ss:ff, mm:ss ou un nombre de secondes."); UpdateInspector(); return; }
        if (Math.Abs(v - current) < 1e-4) { UpdateInspector(); return; }
        double? start = tag == "start" ? v : null;
        double? len = tag == "len" ? v : tag == "end" ? v - c.TimelineStart : null;
        if (len is <= 0) { SetStatus("La fin doit être après le début."); UpdateInspector(); return; }
        AppState.Undo.Capture(Project);
        var r = TimelineEditor.SetClipTiming(Project, c, start, len, out var msg);
        if (r != TimelineEditor.TimingResult.Changed) AppState.Undo.DropLast();
        else MarkDirty();
        AfterEdit();
        SetStatus(r == TimelineEditor.TimingResult.Changed ? (msg.Length > 0 ? msg : $"Clip : début {Fmt.Timecode(c.TimelineStart, fps)}, durée {Fmt.Timecode(c.Length, fps)}" + (c.HasSpeed ? $" · vitesse ×{c.Speed:0.###} (vidéo entière conservée)." : ".")) : msg);
    }

    // ───────────────────────── Réglages du projet ─────────────────────────

    private void OnProjectSettings(object sender, RoutedEventArgs e) => ShowProjectSettings(false, false);
    private void OnPerfSettings(object sender, RoutedEventArgs e) => ShowProjectSettings(true, false);
    private void OnAutoOptimize(object sender, RoutedEventArgs e) => ShowProjectSettings(true, true);

    private void ShowProjectSettings(bool perf, bool auto)
    {
        var dlg = new ProjectSettingsWindow(Project, perf, auto) { Owner = this };
        var ok = dlg.ShowDialog() == true;
        if (dlg.PerfChanged)
        {
            AppState.ApplyPerf();
            PreviewGrabber.Cache.Clear();
            MarkDirty();
            RefreshProxyInfo();
            AfterEdit();
            SchedulePreview();
        }
        if (!ok) return;
        AppState.Undo.Capture(Project);
        Project.Fps = dlg.Fps;
        Project.Width = dlg.CanvasW;
        Project.Height = dlg.CanvasH;
        MarkDirty();
        AfterEdit();
        SetStatus($"Projet : {(Project.Fps > 0 ? Project.Fps.ToString("0.###", CultureInfo.InvariantCulture) + " fps" : "cadence automatique")} · " +
                  (Project.Width > 0 ? $"zone de travail {Project.Width}x{Project.Height}" : "zone de travail automatique"));
    }

    // ───────────────────────── Performance : proxys et bannière ─────────────────────────

    private readonly System.Windows.Threading.DispatcherTimer _proxyTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool _proxyTimerInit;
    private HashSet<string> _proxyReadyNotified = new();

    private void OnProxyChanged(string id)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_proxyTimerInit)
            {
                _proxyTimerInit = true;
                _proxyTimer.Tick += (_, _) =>
                {
                    _proxyTimer.Stop();
                    RefreshProxyInfo();
                    BinList.Items.Refresh();
                };
            }
            if (!_proxyTimer.IsEnabled) _proxyTimer.Start();
            var s = Project.Source(id);
            if (s != null && AppState.Proxies.StatusOf(s).State == ProxyState.Ready && _proxyReadyNotified.Add(id))
            {
                MarkDirty();
                PreviewGrabber.Cache.Clear();
                SchedulePreview();
                SetStatus($"Proxy prêt : {s.FileName}");
            }
        });
    }

    private void RefreshProxyInfo()
    {
        var perf = Project.Perf;
        foreach (var s in Project.Sources)
        {
            if (s.FirstVideo == null) { s.ProxyInfo = ""; continue; }
            var (st, prog, err) = AppState.Proxies.StatusOf(s);
            s.ProxyInfo = st switch
            {
                ProxyState.Ready => ProxyBuilder.PathIfValid(perf, s) is { } path
                    ? $"Proxy {perf[s.Id]?.Height ?? 540}p prêt · {new FileInfo(path).Length / 1048576} Mo"
                    : (ProxyBuilder.IsValid(perf, s, perf[s.Id], out _) ? "Proxy prêt (désactivé dans le projet)" : ""),
                ProxyState.Building => $"Proxy en cours… {prog:P0}",
                ProxyState.Queued => "Proxy en attente…",
                ProxyState.Failed => "⚠ Proxy impossible : " + err,
                _ => "",
            };
        }
    }

    private void OnBinProxyCreate(object sender, RoutedEventArgs e)
    {
        if (BinList.SelectedItem is not MediaSource src) return;
        if (src.FirstVideo == null) { SetStatus("Ce média n'a pas de vidéo."); return; }
        if (!PerfPanel.EnsureProxyDir(this, Project)) return;
        Project.Perf.ProxyEnabled = true;
        _proxyReadyNotified.Remove(src.Id);
        AppState.Proxies.Enqueue(src);
        MarkDirty();
        SetStatus($"Création du proxy {Project.Perf.ProxyHeight}p de {src.FileName} en arrière-plan…");
    }

    private void OnBinProxyDelete(object sender, RoutedEventArgs e)
    {
        if (BinList.SelectedItem is not MediaSource src) return;
        AppState.Proxies.Cancel(src.Id);
        ProxyBuilder.Delete(Project.Perf, src.Id);
        _proxyReadyNotified.Remove(src.Id);
        MarkDirty();
        RefreshProxyInfo();
        BinList.Items.Refresh();
        PreviewGrabber.Cache.Clear();
        SchedulePreview();
    }

    private void OnFullToggle(object sender, RoutedEventArgs e)
    {
        AppState.FullFrame = FullBtn.IsChecked == true;
        SetStatus(AppState.FullFrame ? "Aperçu plein format : image d'origine, sans proxy ni réduction." : "Aperçu fluide (proxy et cache).");
        SchedulePreview();
    }

    private int _bannerLevelShown = -1;

    private void CheckPerfLevel()
    {
        try
        {
            var m = ProjectMetrics.Measure(Project);
            var perf = Project.Perf;
            if (m.Level >= 1 && m.Level > perf.LastAdvisedLevel && m.Level != _bannerLevelShown && !(perf.ProxyEnabled && perf.ProxyAuto))
            {
                _bannerLevelShown = m.Level;
                PerfBannerText.Text = $"Projet volumineux ({m.LevelName.ToLowerInvariant()} : {m.Clips} clips, {m.SourceHours:0.0} h de sources). Activer le mode fluide (proxys, cache, mémoire) ?";
                PerfBanner.Visibility = Visibility.Visible;
            }
            else if (m.Level == 0) { PerfBanner.Visibility = Visibility.Collapsed; _bannerLevelShown = -1; }
        }
        catch { /* la bannière est facultative */ }
    }

    private void OnBannerOptimize(object sender, RoutedEventArgs e)
    {
        PerfBanner.Visibility = Visibility.Collapsed;
        Project.Perf.LastAdvisedLevel = ProjectMetrics.Measure(Project).Level;
        MarkDirty();
        ShowProjectSettings(true, true);
    }

    private void OnBannerDismiss(object sender, RoutedEventArgs e)
    {
        PerfBanner.Visibility = Visibility.Collapsed;
        Project.Perf.LastAdvisedLevel = ProjectMetrics.Measure(Project).Level;
        MarkDirty();
    }

    private void OnSnapToggle(object sender, RoutedEventArgs e)
    {
        Timeline.SnapEdges = SnapEdgesBtn.IsChecked == true;
        Timeline.SnapKeyframes = SnapKeyBtn.IsChecked == true;
    }

    // ───────────────────────── Navigation / zoom ─────────────────────────

    private void OnZoomIn(object sender, RoutedEventArgs e) => Timeline.ZoomBy(1.4);
    private void OnZoomOut(object sender, RoutedEventArgs e) => Timeline.ZoomBy(1 / 1.4);
    private void OnFit(object sender, RoutedEventArgs e) => Timeline.FitToProject();

    private void SyncScrollBar()
    {
        if (_syncingScroll) return;
        _syncingScroll = true;
        var visible = Math.Max(1, (Timeline.ActualWidth - TimelineControl.HeaderW) / Timeline.Zoom);
        var total = Math.Max(Project.Duration + visible * 0.5, visible);
        HScroll.Maximum = Math.Max(0, total - visible);
        HScroll.ViewportSize = visible;
        HScroll.LargeChange = visible * 0.9;
        HScroll.SmallChange = visible * 0.1;
        HScroll.Value = Math.Min(Timeline.Offset, HScroll.Maximum);
        _syncingScroll = false;
    }

    private void OnHScroll(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingScroll) return;
        _syncingScroll = true;
        Timeline.SetView(Timeline.Zoom, HScroll.Value);
        _syncingScroll = false;
    }

    private double Fps()
    {
        if (Project.Fps > 0) return Project.Fps;
        var (clip, src) = TopVideoAt(Timeline.Playhead);
        var s = clip != null ? src?.Stream(clip.StreamIndex) : Project.Sources.SelectMany(x => x.Streams).FirstOrDefault(x => x.Kind == TrackKind.Video);
        return s is { Fps: > 0 } ? s.Fps : 25;
    }

    private void StepFrames(int n)
    {
        Timeline.SetPlayhead(Math.Max(0, Timeline.Playhead + n / Fps()), true);
        Timeline.EnsurePlayheadVisible();
    }

    private void OnPrevFrame(object sender, RoutedEventArgs e) => StepFrames(-1);
    private void OnNextFrame(object sender, RoutedEventArgs e) => StepFrames(1);

    private void JumpKeyframe(bool forward)
    {
        var t = Timeline.Playhead;
        var (clip, src) = TopVideoAt(t);
        if (clip == null || src == null) return;
        var ki = AppState.TryKeyframes(src, clip.StreamIndex);
        if (ki == null) { SetStatus("Images clés en cours de lecture…"); return; }
        var st = clip.SrcAt(t);
        double? target = forward ? ki.NextAfter(st) : (ki.PrevAtOrBefore(st - 0.001) is var p && p < st - 0.0005 ? p : null);
        if (!target.HasValue) return;
        Timeline.SetPlayhead(clip.TlAt(target.Value), true);
        Timeline.EnsurePlayheadVisible();
    }

    private void OnPrevKey(object sender, RoutedEventArgs e) => JumpKeyframe(false);
    private void OnNextKey(object sender, RoutedEventArgs e) => JumpKeyframe(true);

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && BinList.IsKeyboardFocusWithin && BinList.SelectedItem is MediaSource)
        {
            RemoveSelectedSource();
            e.Handled = true;
            return;
        }
        if (Keyboard.FocusedElement is TextBox) return;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        switch (e.Key)
        {
            case Key.S when ctrl: SaveProject(shift); break;
            case Key.S: OnSplit(this, e); break;
            case Key.O when ctrl: OnOpenProject(this, e); break;
            case Key.I when ctrl: OnImport(this, e); break;
            case Key.E when ctrl: OnExport(this, e); break;
            case Key.Z when ctrl: OnUndo(this, e); break;
            case Key.Y when ctrl: OnRedo(this, e); break;
            case Key.Delete: DeleteSelection(shift); break;
            case Key.Left when ctrl: JumpKeyframe(false); break;
            case Key.Right when ctrl: JumpKeyframe(true); break;
            case Key.Left: StepFrames(shift ? -10 : -1); break;
            case Key.Right: StepFrames(shift ? 10 : 1); break;
            case Key.Home: Timeline.SetPlayhead(0, true); Timeline.EnsurePlayheadVisible(); break;
            case Key.End: Timeline.SetPlayhead(Project.Duration, true); Timeline.EnsurePlayheadVisible(); break;
            case Key.Space: OnPlay(this, e); break;
            case Key.OemPlus or Key.Add: Timeline.ZoomBy(1.4); break;
            case Key.OemMinus or Key.Subtract: Timeline.ZoomBy(1 / 1.4); break;
            default: return;
        }
        e.Handled = true;
    }

    // ───────────────────────── Aperçu ─────────────────────────

    private (Clip? clip, MediaSource? src) TopVideoAt(double t)
    {
        foreach (var tr in Project.Tracks.Where(x => x.Kind == TrackKind.Video && !x.Muted).Reverse())
            foreach (var c in tr.Clips)
                if (t >= c.TimelineStart && t < c.End) return (c, Project.Source(c.SourceId));
        return (null, null);
    }

    private void SchedulePreview()
    {
        _previewCts?.Cancel();
        var cts = _previewCts = new CancellationTokenSource();
        var t = Timeline.Playhead;
        _ = UpdatePreviewAsync(t, cts.Token);
    }

    private (double w, double h) CanvasSize()
    {
        if (Project.Width >= 16 && Project.Height >= 16) return (Project.Width, Project.Height);
        StreamInfo? best = null;
        foreach (var c in Project.Tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Clips))
        {
            var st = Project.Source(c.SourceId)?.Stream(c.StreamIndex);
            if (st != null && st.Width > 0 && (best == null || (long)st.Width * st.Height > (long)best.Width * best.Height)) best = st;
        }
        return best == null ? (1920, 1080) : (best.Width, best.Height);
    }

    private void SyncStageSelection()
    {
        var sel = Project.AllClips.Where(c => Timeline.Selection.Contains(c.Id) && Project.TrackOf(c)?.Kind == TrackKind.Video)
            .OrderBy(c => Math.Abs(Timeline.Playhead - c.TimelineStart)).ToList();
        var active = sel.FirstOrDefault(c => Timeline.Playhead >= c.TimelineStart && Timeline.Playhead < c.End) ?? sel.FirstOrDefault();
        Stage.SelectedClipId = active?.Id;
        foreach (var m in _monitors) m.View.SelectedClipId = active?.Id;
    }

    private async Task UpdatePreviewAsync(double t, CancellationToken ct)
    {
        try
        {
            await Task.Delay(130, ct);
            _ = UpdateSubtitleOverlayAsync(t, ct);
            var tools = AppState.Tools;
            // Pistes vidéo de bas en haut : chaque clip actif sous la tête de lecture devient une couche.
            var active = new List<(Clip clip, MediaSource src)>();
            foreach (var tr in Project.Tracks.Where(x => x.Kind == TrackKind.Video && !x.Muted))
                foreach (var c in tr.Clips)
                    if (t >= c.TimelineStart && t < c.End && Project.Source(c.SourceId) is { } s && File.Exists(s.Path))
                        active.Add((c, s));

            var showHint = Project.Sources.Count == 0;
            if (tools == null || active.Count == 0)
            {
                ShowMonitors(new List<PreviewStage.Layer>(), new List<string>(), CanvasSize().w, CanvasSize().h);
                PreviewHint.Visibility = PreviewDrop.Visibility = showHint ? Visibility.Visible : Visibility.Collapsed;
                return;
            }

            var grabs = await Task.WhenAll(active.Select(a =>
                PreviewGrabber.GrabAsync(tools, a.src, a.clip.SrcAt(t), AppState.FullFrame, ct)));
            if (ct.IsCancellationRequested) return;

            var layers = new List<PreviewStage.Layer>();
            var labels = new List<string>();
            for (var i = 0; i < active.Count; i++)
            {
                if (grabs[i] == null) continue;
                labels.Add($"{Project.TrackOf(active[i].clip)?.Name ?? "V"} · {active[i].src.FileName}");
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = new MemoryStream(grabs[i]!);
                bmp.EndInit();
                bmp.Freeze();
                layers.Add(new PreviewStage.Layer(active[i].clip.Id, bmp));
            }
            var (cw, ch) = CanvasSize();
            ShowMonitors(layers, labels, cw, ch);
            SyncStageSelection();
            PreviewHint.Visibility = PreviewDrop.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
        catch { /* aperçu indisponible pour ce média */ }
    }

    private async Task UpdateSubtitleOverlayAsync(double t, CancellationToken ct)
    {
        try
        {
            var text = "";
            foreach (var tr in Project.Tracks.Where(x => x.Kind == TrackKind.Subtitle && !x.Muted))
            {
                var c = tr.Clips.FirstOrDefault(c => t >= c.TimelineStart && t < c.End);
                var src = c == null ? null : Project.Source(c.SourceId);
                if (c == null || src == null) continue;
                var cues = await AppState.SubtitleCuesAsync(src, c.StreamIndex);
                var s = SubtitleExport.TextAt(cues, c.SrcAt(t));
                if (s.Length > 0) { text = s; break; }
            }
            if (ct.IsCancellationRequested) return;
            SubOverlayText.Text = System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", "");
            SubOverlay.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch { /* sous-titres indisponibles pour ce média */ }
    }

    /// <summary>
    /// Un retour écran par vidéo active (côte à côte). En recompression, une fenêtre « Sortie » supplémentaire
    /// montre la composition finale et permet de déplacer / redimensionner les clips.
    /// </summary>
    private void ShowMonitors(List<PreviewStage.Layer> layers, List<string> labels, double cw, double ch)
    {
        var compose = Project.Recompress && layers.Count > 0;
        var perTrack = layers.Count > 0 && (!compose || layers.Count > 1);
        var count = perTrack ? layers.Count : 0;

        while (_monitors.Count < count)
        {
            var m = new Monitor();
            m.View.Editable = false;
            m.View.ClipPicked += id => Timeline.SelectOnly(new[] { id });
            _monitors.Add(m);
        }

        for (var i = 0; i < count; i++)
        {
            var m = _monitors[i];
            m.View.Project = Project;
            m.View.Editable = false;
            m.View.SetLayers(new[] { layers[i] }, cw, ch);
            m.Label.Text = labels.Count > i ? labels[i] : "";
        }
        if (compose)
        {
            Stage.Project = Project;
            Stage.Editable = true;
            Stage.SetLayers(layers, cw, ch);
            _output.Label.Text = "Sortie · composition";
        }

        var sig = $"{count}|{compose}";
        if (sig == _hostSignature) return;
        _hostSignature = sig;
        MonitorsHost.Children.Clear();
        MonitorsHost.ColumnDefinitions.Clear();
        var col = 0;
        for (var i = 0; i < count; i++)
        {
            MonitorsHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(_monitors[i].Root, col++);
            MonitorsHost.Children.Add(_monitors[i].Root);
        }
        if (compose)
        {
            MonitorsHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(count > 0 ? 1.6 : 1, GridUnitType.Star) });
            Grid.SetColumn(_output.Root, col);
            MonitorsHost.Children.Add(_output.Root);
        }
    }

    private void OnRecompressToggle(object sender, RoutedEventArgs e)
    {
        Project.Recompress = RecompressBtn.IsChecked == true;
        Stage.Editable = Project.Recompress;
        SchedulePreview();
        MarkDirty();
        SetStatus(Project.Recompress
            ? "Mode recompression : cliquez une vidéo dans l'aperçu, déplacez-la, redimensionnez-la par les coins ou la molette (double-clic pour recentrer)."
            : "Mode sans recompression : les flux sont copiés tels quels, la position et la taille des vidéos ne s'appliquent pas.");
    }

    // ───────────────────────── Panneau médias ─────────────────────────

    private void OnBinRightClick(object sender, MouseButtonEventArgs e)
    {
        var dep = e.OriginalSource as DependencyObject;
        while (dep != null && dep is not ListBoxItem) dep = System.Windows.Media.VisualTreeHelper.GetParent(dep);
        if (dep is ListBoxItem li) li.IsSelected = true;
    }

    private void OnBinAdd(object sender, RoutedEventArgs e) => OnBinDoubleClick(sender, null!);

    private void OnBinRemove(object sender, RoutedEventArgs e) => RemoveSelectedSource();

    private void RemoveSelectedSource()
    {
        if (BinList.SelectedItem is not MediaSource src) return;
        var n = Project.AllClips.Count(c => c.SourceId == src.Id);
        var msg = n > 0
            ? $"Retirer « {src.FileName} » du projet ?\n\n{n} clip(s) qui l'utilisent seront aussi retirés de la timeline. Le fichier n'est pas supprimé du disque."
            : $"Retirer « {src.FileName} » du projet ?\n\nLe fichier n'est pas supprimé du disque.";
        if (MessageBox.Show(this, msg, "Supprimer du projet", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        AppState.Undo.Capture(Project);
        TimelineEditor.RemoveSource(Project, src.Id);
        Timeline.SelectOnly(Array.Empty<string>());
        MarkDirty();
        AfterEdit();
        SetStatus($"« {src.FileName} » retiré du projet.");
    }

    private async void OnBinRelink(object sender, RoutedEventArgs e)
    {
        if (BinList.SelectedItem is not MediaSource src) return;
        var dlg = new OpenFileDialog
        {
            Title = $"Où se trouve « {src.FileName} » ?",
            FileName = src.FileName,
            Filter = $"{src.FileName}|{src.FileName}|Tous les fichiers (*.*)|*.*",
            InitialDirectory = Directory.Exists(Path.GetDirectoryName(src.Path)) ? Path.GetDirectoryName(src.Path) : AppState.Settings.LastProjectDir,
        };
        if (dlg.ShowDialog(this) == true) await RelinkAsync(src, dlg.FileName);
    }

    private async void OnBinRelinkFolder(object sender, RoutedEventArgs e) => await RelinkFromFolderAsync();

    /// <summary>Relie une source à un nouveau chemin après vérification qu'elle contient bien les mêmes flux.</summary>
    private async Task<bool> RelinkAsync(MediaSource src, string newPath)
    {
        if (AppState.Tools == null) { SetStatus("FFmpeg est requis pour vérifier le fichier (⚙ > Mises à jour)."); return false; }
        try
        {
            var probed = await MediaProbe.ProbeAsync(AppState.Tools, newPath);
            var used = Project.AllClips.Where(c => c.SourceId == src.Id).ToList();
            foreach (var c in used)
            {
                var old = src.Stream(c.StreamIndex);
                var now = probed.Stream(c.StreamIndex);
                if (now == null || (old != null && old.Kind != now.Kind))
                {
                    MessageBox.Show(this, $"« {Path.GetFileName(newPath)} » ne contient pas les mêmes flux que la source d'origine (flux {c.StreamIndex} absent ou différent).", "Relier le fichier", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return false;
                }
            }
            if (src.Duration > 0 && Math.Abs(probed.Duration - src.Duration) > 1.0 &&
                MessageBox.Show(this, $"La durée diffère ({Fmt.Timecode(probed.Duration)} au lieu de {Fmt.Timecode(src.Duration)}). Utiliser quand même ce fichier ?",
                    "Relier le fichier", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return false;

            AppState.Undo.Capture(Project);
            src.Path = newPath;
            src.Duration = probed.Duration;
            src.StartTime = probed.StartTime;
            src.FormatBitRate = probed.FormatBitRate;
            src.FormatName = probed.FormatName;
            src.Streams = probed.Streams;
            foreach (var v in src.Streams.Where(s => s.Kind == TrackKind.Video)) _ = AppState.TryKeyframes(src, v.Index);
            MarkDirty();
            AfterEdit();
            SetStatus($"« {src.FileName} » relié : {newPath}");
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Fichier illisible : " + ex.Message, "Relier le fichier", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    /// <summary>Cherche dans un dossier (et ses sous-dossiers) les fichiers des sources introuvables, par leur nom.</summary>
    private async Task RelinkFromFolderAsync()
    {
        var missing = Project.Sources.Where(s => s.Missing).ToList();
        if (missing.Count == 0) { SetStatus("Tous les médias du projet sont présents."); return; }
        var dlg = new OpenFolderDialog { Title = $"Dossier où chercher les {missing.Count} média(s) introuvable(s)" };
        if (dlg.ShowDialog(this) != true) return;

        SetStatus("Recherche dans " + dlg.FolderName + "…");
        var wanted = missing.Select(s => s.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = await Task.Run(() =>
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var opt = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };
            foreach (var f in Directory.EnumerateFiles(dlg.FolderName, "*", opt))
            {
                var name = Path.GetFileName(f);
                if (wanted.Contains(name)) map.TryAdd(name, f);
                if (map.Count == wanted.Count) break;
            }
            return map;
        });

        var ok = 0;
        foreach (var s in missing)
            if (found.TryGetValue(s.FileName, out var path) && await RelinkAsync(s, path)) ok++;
        SetStatus($"{ok} média(s) retrouvé(s) sur {missing.Count}." + (ok < missing.Count ? " Les autres restent introuvables." : ""));
    }

    private void OnPlay(object sender, RoutedEventArgs e)
    {
        var (clip, src) = TopVideoAt(Timeline.Playhead);
        if (clip == null || src == null)
        {
            var a = Project.Tracks.Where(t => t.Kind == TrackKind.Audio && !t.Muted).SelectMany(t => t.Clips)
                .FirstOrDefault(c => Timeline.Playhead >= c.TimelineStart && Timeline.Playhead < c.End);
            if (a == null) return;
            clip = a;
            src = Project.Source(a.SourceId);
        }
        var play = AppState.Tools?.FfplayPath;
        if (play == null || src == null)
        {
            SetStatus("ffplay est introuvable (installez FFmpeg complet via ⚙ > Mises à jour).");
            return;
        }
        var psi = new ProcessStartInfo(play) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-autoexit", "-ss", Fmt.Sec(clip.SrcAt(Timeline.Playhead)), "-window_title", "Lecture – " + src.FileName, src.Path })
            psi.ArgumentList.Add(a);
        try { Process.Start(psi); } catch (Exception ex) { SetStatus("Lecture impossible : " + ex.Message); }
    }

    // ───────────────────────── Export / réglages ─────────────────────────

    private void OnExport(object sender, RoutedEventArgs e)
    {
        if (AppState.Tools == null) { SetStatus("FFmpeg est requis pour exporter (⚙ > Mises à jour)."); return; }
        if (Project.Duration <= 0) { SetStatus("La timeline est vide."); return; }
        AppState.Proxies.Paused = true;
        try { new ExportWindow { Owner = this }.ShowDialog(); }
        finally { AppState.Proxies.Paused = false; }
    }

    private void OnSettings(object sender, RoutedEventArgs e)
    {
        new SettingsWindow { Owner = this }.ShowDialog();
        AppState.ReloadTools();
        AfterEdit();
    }

    // ───────────────────────── Divers ─────────────────────────

    private void UpdateTime()
    {
        TimeText.Text = Fmt.Timecode(Timeline.Playhead, Fps()) + "  /  " + Fmt.Timecode(Project.Duration, Fps());
    }

    private void UpdateStatus()
    {
        if (Timeline.Selection.Count == 0) return;
        var clips = Project.AllClips.Where(c => Timeline.Selection.Contains(c.Id)).ToList();
        if (clips.Count == 1)
        {
            var c = clips[0];
            SetStatus($"{c.Name} · début {Fmt.Timecode(c.TimelineStart)} · durée {Fmt.Timecode(c.Length)} · source {Fmt.Timecode(c.SourceIn)}→{Fmt.Timecode(c.SourceOut)}" + (c.HasSpeed ? $" · vitesse ×{c.Speed:0.###}" : ""));
        }
        else SetStatus($"{clips.Count} clips sélectionnés");
    }

    private void SetStatus(string s) => StatusText.Text = s;

    public void ShowProgress(double? p, string text)
    {
        if (p == null) { StatusProgress.Visibility = Visibility.Collapsed; return; }
        StatusProgress.Visibility = Visibility.Visible;
        StatusProgress.Value = p.Value;
        if (!string.IsNullOrEmpty(text)) SetStatus(text);
    }
}
