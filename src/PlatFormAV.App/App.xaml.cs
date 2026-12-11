using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using PlatFormAV.Core.Update;

namespace PlatFormAV.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Les arguments FFmpeg et les JSON doivent toujours utiliser le point décimal.
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        // Supprime les fichiers *.old laissés par une mise à jour précédente.
        AppUpdater.CleanupOld(AppContext.BaseDirectory);
        PlatFormAV.Core.Tools.ExtraToolsInstaller.SevenZipExtractor = SevenZip.ExtractAsync;
        DispatcherUnhandledException += (_, ex) =>
        {
            MessageBox.Show(ex.Exception.Message, "PlatFormAV – erreur", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };
        // Barre de titre sombre (Windows 10 2004+ / 11) pour toutes les fenêtres.
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
        {
            try
            {
                var hwnd = new WindowInteropHelper((Window)s).Handle;
                var on = 1;
                DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int));
            }
            catch { /* cosmétique uniquement */ }
        }));
        base.OnStartup(e);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
