using System.Windows;
using PlatFormAV.Core.Update;

namespace PlatFormAV.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Supprime les fichiers *.old laissés par une mise à jour précédente.
        AppUpdater.CleanupOld(AppContext.BaseDirectory);
        DispatcherUnhandledException += (_, ex) =>
        {
            MessageBox.Show(ex.Exception.Message, "PlatFormAV – erreur", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };
        base.OnStartup(e);
    }
}
