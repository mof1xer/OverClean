using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;

namespace SysCenter;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += App_DispatcherUnhandledException;

        bool minimized = e.Args != null &&
                         e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        var main = new MainWindow();
        main.ShowInTaskbar = !minimized;
        main.WindowState = minimized ? WindowState.Minimized : WindowState.Normal;
        MainWindow = main;
        main.Show();
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SysCenter", "startup_error.log");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath));
            File.WriteAllText(logPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]\n{e.Exception}\n");
        }
        catch { }

        MessageBox.Show(
            "При запуске произошла ошибка:\n" + e.Exception.Message +
            $"\n\nПодробности записаны в:\n{logPath}",
            "SysCenter — Ошибка запуска",
            MessageBoxButton.OK,
            MessageBoxImage.Error);

        e.Handled = true;
        Shutdown(1);
    }
}