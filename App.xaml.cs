using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace OsuMusicPlayer;

public partial class App : System.Windows.Application
{
    public static bool StartMinimized { get; private set; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    protected override void OnStartup(StartupEventArgs e)
    {
        StartMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash(args.Exception);
            System.Windows.MessageBox.Show(
                $"Произошла ошибка в NoCircles:\n\n{args.Exception.Message}\n\nПодробности сохранены в %TEMP%\\NoCircles-crash.log",
                "NoCircles — Ошибка",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                LogCrash(ex);
                try
                {
                    System.Windows.MessageBox.Show(
                        $"Критическая ошибка запуска:\n\n{ex.Message}\n\nЛог: %TEMP%\\NoCircles-crash.log",
                        "NoCircles — Ошибка",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
                catch { }
            }
        };

        base.OnStartup(e);
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            string logPath = Path.Combine(Path.GetTempPath(), "NoCircles-crash.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]\n{ex}\n\n");
        }
        catch { }
    }

    public static void EnableDarkTitleBar(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int dark = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
            // Request Windows 11 native rounded corners (DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2)
            int round = 2;
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
        };
    }
}
