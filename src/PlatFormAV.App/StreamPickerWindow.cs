using System.Windows;
using System.Windows.Controls;
using PlatFormAV.Core.Models;

namespace PlatFormAV.App;

/// <summary>Choix des pistes (vidéo, audio, sous-titres) d'un média à poser sur la table de montage.</summary>
public sealed class StreamPickerWindow : Window
{
    private readonly List<(CheckBox Box, int Index)> _boxes = new();
    public HashSet<int> Selected { get; private set; } = new();

    public StreamPickerWindow(MediaSource src)
    {
        Title = "Pistes à placer sur la table de montage";
        Background = (System.Windows.Media.Brush)Application.Current.FindResource("Bg");
        Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Fg");
        Width = 560;
        SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height - 40;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = src.FileName, FontWeight = FontWeights.SemiBold, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis });
        root.Children.Add(UiHelpers.Note("Cochez les pistes à ajouter. Les sous-titres arrivent sur une piste S ; les pistes cochées restent liées entre elles."));

        var list = new StackPanel();
        void Section(string title, TrackKind kind, bool defaultOn)
        {
            var items = src.Streams.Where(s => s.Kind == kind).ToList();
            if (items.Count == 0) return;
            list.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.FindResource("SectionTitle"), Margin = new Thickness(0, 10, 0, 4) });
            foreach (var s in items)
            {
                var cb = new CheckBox
                {
                    Content = $"#{s.Index}  {s.Summary}" + (s.Title.Length > 0 && kind != TrackKind.Subtitle ? $"  « {s.Title} »" : ""),
                    IsChecked = defaultOn, Margin = new Thickness(4, 3, 0, 3),
                };
                _boxes.Add((cb, s.Index));
                list.Children.Add(cb);
            }
        }
        Section("VIDÉO", TrackKind.Video, true);
        Section("AUDIO", TrackKind.Audio, true);
        Section("SOUS-TITRES", TrackKind.Subtitle, false);
        root.Children.Add(new ScrollViewer { Content = list, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var quick = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        var all = new Button { Content = "Tout cocher", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 8, 0) };
        all.Click += (_, _) => { foreach (var (b, _) in _boxes) b.IsChecked = true; };
        var none = new Button { Content = "Tout décocher", Padding = new Thickness(10, 3, 10, 3) };
        none.Click += (_, _) => { foreach (var (b, _) in _boxes) b.IsChecked = false; };
        quick.Children.Add(all);
        quick.Children.Add(none);
        root.Children.Add(quick);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var ok = new Button { Content = "Ajouter", Width = 100, IsDefault = true, Style = (Style)Application.Current.FindResource("PrimaryBtn") };
        var cancel = new Button { Content = "Annuler", Width = 90, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        ok.Click += (_, _) =>
        {
            Selected = _boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Index).ToHashSet();
            if (Selected.Count == 0) { MessageBox.Show(this, "Cochez au moins une piste.", "Pistes", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            DialogResult = true;
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        Content = root;
    }
}
