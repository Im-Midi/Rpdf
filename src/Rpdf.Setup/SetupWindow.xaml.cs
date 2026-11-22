using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Rpdf.Setup;

public partial class SetupWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private bool _installed;
    private string _installedExe = string.Empty;

    public SetupWindow()
    {
        InitializeComponent();
        TxtInstallDir.Text = SetupEngine.DefaultInstallDir;
        SourceInitialized += (_, _) =>
        {
            try
            {
                int pref = 2;
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                    _ = DwmSetWindowAttribute(hwnd, 33, ref pref, sizeof(int));
            }
            catch { }
        };
    }

    private async void BtnAction_Click(object sender, RoutedEventArgs e)
    {
        if (_installed)
        {
            if (File.Exists(_installedExe))
            {
                Process.Start(new ProcessStartInfo(_installedExe) { UseShellExecute = true });
            }
            Close();
            return;
        }

        string dir = TxtInstallDir.Text.Trim();
        if (string.IsNullOrWhiteSpace(dir)) dir = SetupEngine.DefaultInstallDir;
        bool desktop = ChkDesktopShortcut.IsChecked == true;
        bool setDefault = ChkSetDefaultPdf.IsChecked == true;

        BtnAction.IsEnabled = false;
        StatusText.Text = "正在释放程序并注册 Windows PDF 关联...";

        try
        {
            await Task.Run(() => SetupEngine.Install(dir, desktop, setDefault, launchSystemPrompt: false));
            _installedExe = SetupEngine.InstalledExePath(dir);
            _installed = true;

            if (setDefault && !Rpdf.Core.SystemIntegration.WindowsShellRegistrar.IsRpdfRegisteredDefaultForPdf())
            {
                Rpdf.Core.SystemIntegration.WindowsShellRegistrar.TryLaunchSystemDefaultAppsPrompt();
            }

            StatusText.Text = $"安装完成！已安装到 {dir} 并已写入系统 PDF 打开与打印关联。";
            BtnAction.Content = "立即启动 Rpdf";
            BtnAction.IsEnabled = true;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"安装失败：{ex.Message}";
            BtnAction.IsEnabled = true;
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
