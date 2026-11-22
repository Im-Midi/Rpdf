using System.IO;
using System.Windows;
using Rpdf.App.Services;
using Rpdf.App.Themes;

namespace Rpdf.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var settings = AppSettings.Load();
        MatteThemeManager.ApplyTheme(settings.ThemeMode, settings.PaperTint);

        string? fileToOpen = null;
        bool printMode = false;
        string? printerName = null;

        for (int i = 0; i < e.Args.Length; i++)
        {
            string arg = e.Args[i];
            if (string.Equals(arg, "/p", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
            {
                printMode = true;
                fileToOpen = e.Args[++i];
            }
            else if (string.Equals(arg, "/pt", StringComparison.OrdinalIgnoreCase) && i + 2 < e.Args.Length)
            {
                printMode = true;
                fileToOpen = e.Args[++i];
                printerName = e.Args[++i];
            }
            else if (!arg.StartsWith('/') && File.Exists(arg))
            {
                fileToOpen = arg;
            }
        }

        if (printMode && !string.IsNullOrWhiteSpace(fileToOpen) && File.Exists(fileToOpen))
        {
            try
            {
                byte[] pdfBytes = await File.ReadAllBytesAsync(fileToOpen);
                if (printerName != null)
                    await PdfPrintService.PrintDirectAsync(pdfBytes, Path.GetFileName(fileToOpen), printerName);
                else
                    await PdfPrintService.PrintInteractiveAsync(null, pdfBytes, Path.GetFileName(fileToOpen), 0, settings);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"打印 PDF 失败：{ex.Message}", "Rpdf 打印", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            Shutdown();
            return;
        }

        ShutdownMode = ShutdownMode.OnMainWindowClose;
        var win = new MainWindow(settings, fileToOpen);
        MainWindow = win;
        win.Show();
    }
}
