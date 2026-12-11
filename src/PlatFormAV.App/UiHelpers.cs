using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PlatFormAV.App;

/// <summary>Petites fabriques pour construire les formulaires (Paramètres, Export) sans XAML répétitif.</summary>
public static class UiHelpers
{
    public static ComboBox Combo(params (string Text, object Value)[] items)
    {
        var c = new ComboBox { MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var (text, value) in items) c.Items.Add(new ComboBoxItem { Content = text, Tag = value });
        if (c.Items.Count > 0) c.SelectedIndex = 0;
        return c;
    }

    public static void Select(ComboBox c, object value)
    {
        foreach (ComboBoxItem it in c.Items)
            if (Equals(it.Tag, value)) { c.SelectedItem = it; return; }
        if (c.Items.Count > 0 && c.SelectedIndex < 0) c.SelectedIndex = 0;
    }

    public static T Value<T>(ComboBox c) => (T)((ComboBoxItem)c.SelectedItem).Tag;

    public static TextBox Box(string text = "", double width = 90) =>
        new() { Text = text, Width = width, HorizontalAlignment = HorizontalAlignment.Left };

    public static int Int(TextBox b, int fallback) => int.TryParse(b.Text.Trim(), out var v) && v >= 0 ? v : fallback;

    public static double Dbl(TextBox b, double fallback) =>
        double.TryParse(b.Text.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;

    public static Grid Row(Panel parent, string label, UIElement control, string? hint = null)
    {
        var g = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 8, 0), Background = System.Windows.Media.Brushes.Transparent };
        Grid.SetColumn(control, 1);
        g.Children.Add(l);
        g.Children.Add(control);
        if (hint != null)
        {
            l.ToolTip = new ToolTip { Content = new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, MaxWidth = 380 } };
            ToolTipService.SetShowDuration(l, 40000);
            ToolTipService.SetInitialShowDelay(l, 150);
            if (control is FrameworkElement fe) fe.ToolTip = hint;
        }
        parent.Children.Add(g);
        return g;
    }

    public static GroupBox Group(Panel parent, string title)
    {
        var sp = new StackPanel();
        var gb = new GroupBox { Header = title, Content = sp };
        parent.Children.Add(gb);
        return gb;
    }

    public static StackPanel Body(GroupBox g) => (StackPanel)g.Content;

    public static TextBlock Note(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(0x97, 0xA0, 0xAF)),
        Margin = new Thickness(0, 2, 0, 6), FontSize = 12,
    };
}
