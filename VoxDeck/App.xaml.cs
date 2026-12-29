using System.IO;
using System.Windows;

namespace VoxDeck;

public partial class App : Application
{
    public static bool StartMinimizedToTray { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        AppUpdater.CleanupOldBinary();
        StartMinimizedToTray = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));

        base.OnStartup(e);
        DispatcherUnhandledException += (_, ex) =>
        {
            var root = ex.Exception.InnerException ?? ex.Exception;
            try
            {
                string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BananaDesk");
                Directory.CreateDirectory(logDir);
                File.AppendAllText(Path.Combine(logDir, "error.log"), $"[{DateTime.Now:s}] {ex.Exception}\n\n");
            }
            catch { }
            MessageBox.Show($"Erro inesperado no BananaDesk:\n{root.Message}",
                "BananaDesk", MessageBoxButton.OK, MessageBoxImage.Warning);
            ex.Handled = true;
        };
    }
}
