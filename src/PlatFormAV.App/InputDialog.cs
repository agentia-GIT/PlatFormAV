using System.Windows;
using System.Windows.Controls;

namespace PlatFormAV.App;

public sealed class InputDialog : Window
{
    private readonly TextBox _box;
    public string Value => _box.Text;

    public InputDialog(string title, string prompt, string initial)
    {
        Title = title;
        Background = (System.Windows.Media.Brush)Application.Current.FindResource("Bg");
        Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Fg");
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var sp = new StackPanel { Margin = new Thickness(14) };
        sp.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        _box = new TextBox { Text = initial };
        sp.Children.Add(_box);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var ok = new Button { Content = "OK", Width = 80, IsDefault = true };
        var cancel = new Button { Content = "Annuler", Width = 80, IsCancel = true };
        ok.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        sp.Children.Add(buttons);
        Content = sp;
        Loaded += (_, _) => { _box.Focus(); _box.SelectAll(); };
    }
}
