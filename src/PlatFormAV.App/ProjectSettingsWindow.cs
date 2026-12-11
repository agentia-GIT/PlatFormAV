using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using PlatFormAV.Core.Models;

namespace PlatFormAV.App;

/// <summary>Réglages du projet : cadence (fps) et dimensions de la zone de travail vidéo.</summary>
public sealed class ProjectSettingsWindow : Window
{
    private readonly ComboBox _fps = new() { MinWidth = 260 };
    private readonly ComboBox _size = new() { MinWidth = 260 };
    private readonly TextBox _w = new() { Width = 80 };
    private readonly TextBox _h = new() { Width = 80 };

    public double Fps { get; private set; }
    public int CanvasW { get; private set; }
    public int CanvasH { get; private set; }

    private sealed record Item<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly PerfPanel _perf;
    /// <summary>Vrai si un réglage de performance a changé (ils s'appliquent immédiatement).</summary>
    public bool PerfChanged { get; private set; }

    public ProjectSettingsWindow(Project p, bool startOnPerf = false, bool runAuto = false)
    {
        Title = "Réglages du projet";
        Background = (System.Windows.Media.Brush)Application.Current.FindResource("Bg");
        Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Fg");
        Width = 700;
        Height = Math.Min(760, SystemParameters.WorkArea.Height - 40);
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var srcFps = p.Sources.SelectMany(s => s.Streams).Where(s => s.Kind == TrackKind.Video && s.Fps > 0).Select(s => Math.Round(s.Fps, 3)).Distinct().ToList();
        var fpsItems = new List<Item<double>> { new(0, srcFps.Count > 0 ? $"Automatique — cadence de la première vidéo ({srcFps[0].ToString("0.###", CultureInfo.InvariantCulture)} fps)" : "Automatique") };
        foreach (var f in srcFps) fpsItems.Add(new(f, $"{f.ToString("0.###", CultureInfo.InvariantCulture)} fps  (sur la table de montage)"));
        foreach (var f in new[] { 23.976, 24, 25, 29.97, 30, 50, 59.94, 60 })
            if (!srcFps.Any(x => Math.Abs(x - f) < 0.005)) fpsItems.Add(new(f, $"{f.ToString("0.###", CultureInfo.InvariantCulture)} fps"));
        _fps.ItemsSource = fpsItems;
        _fps.SelectedItem = fpsItems.FirstOrDefault(i => Math.Abs(i.Value - p.Fps) < 0.005) ?? fpsItems[0];

        var used = p.AllClips.Where(c => p.TrackOf(c)?.Kind == TrackKind.Video)
            .Select(c => p.Source(c.SourceId)?.Stream(c.StreamIndex)).Where(s => s != null && s.Width > 0)
            .GroupBy(s => (s!.Width / 2 * 2, s.Height / 2 * 2)).OrderByDescending(g => (long)g.Key.Item1 * g.Key.Item2).Select(g => g.Key).ToList();
        var sizeItems = new List<Item<(int, int)>> { new((0, 0), used.Count > 0 ? $"Automatique — plus grande vidéo ({used[0].Item1}x{used[0].Item2})" : "Automatique") };
        foreach (var (w, h) in used) sizeItems.Add(new((w, h), $"{w} x {h}  (sur la table de montage)"));
        foreach (var (w, h, n) in new[] { (3840, 2160, "4K UHD"), (2560, 1440, "QHD"), (1920, 1080, "Full HD"), (1280, 720, "HD"), (1080, 1920, "Vertical 9:16"), (1080, 1080, "Carré 1:1"), (854, 480, "480p") })
            if (!used.Contains((w, h))) sizeItems.Add(new((w, h), $"{w} x {h}  ({n})"));
        sizeItems.Add(new((-1, -1), "Personnalisé…"));
        _size.ItemsSource = sizeItems;
        var cur = sizeItems.FirstOrDefault(i => i.Value == (p.Width, p.Height));
        _w.Text = p.Width > 0 ? p.Width.ToString() : "1920";
        _h.Text = p.Height > 0 ? p.Height.ToString() : "1080";
        _size.SelectedItem = cur ?? (p.Width > 0 ? sizeItems[^1] : sizeItems[0]);
        var custom = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
        custom.Children.Add(_w);
        custom.Children.Add(new TextBlock { Text = "  x  ", VerticalAlignment = VerticalAlignment.Center });
        custom.Children.Add(_h);
        void Sync() => custom.Visibility = _size.SelectedItem is Item<(int, int)> i && i.Value == (-1, -1) ? Visibility.Visible : Visibility.Collapsed;
        _size.SelectionChanged += (_, _) => Sync();
        Sync();

        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = "Cadence du projet", Margin = new Thickness(0, 0, 0, 4) });
        sp.Children.Add(_fps);
        sp.Children.Add(new TextBlock { Text = "Grille de la timeline, avance image par image et cadence de l'export x265.", Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Muted"), FontSize = 11, Margin = new Thickness(0, 3, 0, 14) });
        sp.Children.Add(new TextBlock { Text = "Zone de travail vidéo (dimensions)", Margin = new Thickness(0, 0, 0, 4) });
        sp.Children.Add(_size);
        sp.Children.Add(custom);
        sp.Children.Add(new TextBlock { Text = "Retour écran et export x265 : les vidéos sont ajustées à cette zone en gardant leurs proportions (bandes noires si besoin). Sans effet sur l'export sans recompression.",
            TextWrapping = TextWrapping.Wrap, Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Muted"), FontSize = 11, Margin = new Thickness(0, 6, 0, 0) });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var ok = new Button { Content = "OK", Width = 90, IsDefault = true, Style = (Style)Application.Current.FindResource("PrimaryBtn") };
        var cancel = new Button { Content = "Annuler", Width = 90, IsCancel = true };
        ok.Click += (_, _) =>
        {
            Fps = (_fps.SelectedItem as Item<double>)?.Value ?? 0;
            var (w, h) = (_size.SelectedItem as Item<(int, int)>)?.Value ?? (0, 0);
            if (w == -1)
            {
                if (!int.TryParse(_w.Text, out w) || !int.TryParse(_h.Text, out h) || w < 16 || h < 16 || w > 16384 || h > 16384)
                { MessageBox.Show(this, "Dimensions invalides (16 à 16384 pixels).", "Projet", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            }
            CanvasW = w / 2 * 2; CanvasH = h / 2 * 2;
            DialogResult = true;
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        sp.Children.Add(buttons);
        var tabs = new TabControl { Margin = new Thickness(8) };
        tabs.Items.Add(new TabItem { Header = "Général", Content = new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });
        _perf = new PerfPanel(p, this);
        _perf.Changed += () => PerfChanged = true;
        tabs.Items.Add(new TabItem { Header = "Performance", Content = _perf });
        if (startOnPerf || runAuto) tabs.SelectedIndex = 1;
        Content = tabs;
        Closed += (_, _) => _perf.CancelWork();
        if (runAuto) Loaded += async (_, _) => await _perf.AutoOptimizeAsync();
    }
}
