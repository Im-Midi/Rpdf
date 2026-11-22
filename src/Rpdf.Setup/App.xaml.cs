using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Principal;
using System.Windows;
using Microsoft.Win32;
using Rpdf.Core.SystemIntegration;

namespace Rpdf.Setup;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool silent = e.Args.Any(a => a.Equals("/silent", StringComparison.OrdinalIgnoreCase) || a.Equals("/s", StringComparison.OrdinalIgnoreCase));
        bool uninstall = e.Args.Any(a => a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase) || a.Equals("/u", StringComparison.OrdinalIgnoreCase));
        bool relaunch = e.Args.Any(a => a.Equals("/relaunch", StringComparison.OrdinalIgnoreCase));
        int? waitPid = null;

        for (int i = 0; i + 1 < e.Args.Length; i++)
        {
            if (e.Args[i].Equals("/wait-pid", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(e.Args[i + 1], out int parsedPid) && parsedPid > 0)
            {
                waitPid = parsedPid;
                break;
            }
        }

        if (waitPid.HasValue)
        {
            try
            {
                using var proc = Process.GetProcessById(waitPid.Value);
                proc.WaitForExit(12000);
            }
            catch
            {
                // Process already exited
            }
        }

        if (uninstall)
        {
            try
            {
                SetupEngine.Uninstall();
                if (!silent)
                    MessageBox.Show("Rpdf 已从您的计算机中干净卸载。", "Rpdf 卸载程序", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown(0);
            }
            catch (Exception ex)
            {
                if (!silent)
                    MessageBox.Show($"卸载过程中出错：{ex.Message}", "Rpdf 卸载程序", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
            return;
        }

        if (silent)
        {
            try
            {
                SetupEngine.Install(
                    SetupEngine.DefaultInstallDir,
                    createDesktopShortcut: true,
                    setDefaultPdfReader: true,
                    launchSystemPrompt: false);

                if (relaunch)
                {
                    string exePath = SetupEngine.InstalledExePath(SetupEngine.DefaultInstallDir);
                    if (File.Exists(exePath))
                    {
                        Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true });
                    }
                }
                Shutdown(0);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"RpdfSetup 静默安装失败: {ex.Message}");
                Shutdown(1);
            }
            return;
        }

        ShutdownMode = ShutdownMode.OnMainWindowClose;
        var win = new SetupWindow();
        MainWindow = win;
        win.Show();
    }
}

public static class SetupEngine
{
    public static string DefaultInstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs",
        "Rpdf");

    public static string InstalledExePath(string installDir) => Path.Combine(installDir, "Rpdf.exe");

    public static void Install(
        string installDir,
        bool createDesktopShortcut,
        bool setDefaultPdfReader,
        bool launchSystemPrompt)
    {
        Directory.CreateDirectory(installDir);

        var asm = Assembly.GetExecutingAssembly();
        string? resName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("payload.zip", StringComparison.OrdinalIgnoreCase));
        if (resName == null)
            throw new InvalidOperationException("安装包内未嵌入 payload.zip，请先通过 build.ps1 打包发布。");

        RetryIo(() =>
        {
            using Stream? rs = asm.GetManifestResourceStream(resName)
                ?? throw new InvalidOperationException("无法读取内嵌安装包资源。");
            using var zip = new ZipArchive(rs, ZipArchiveMode.Read);
            zip.ExtractToDirectory(installDir, overwriteFiles: true);
        });

        string exePath = InstalledExePath(installDir);
        if (!File.Exists(exePath))
            throw new FileNotFoundException("解压后未找到 Rpdf.exe。", exePath);

        // Copy uninstaller executable into install directory
        string uninstallerPath = Path.Combine(installDir, "RpdfUninstall.exe");
        string? selfExe = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(selfExe) && File.Exists(selfExe) &&
            !string.Equals(selfExe, uninstallerPath, StringComparison.OrdinalIgnoreCase))
        {
            RetryIo(() => File.Copy(selfExe, uninstallerPath, overwrite: true));
        }

        // Shortcuts
        if (createDesktopShortcut)
        {
            string desktopLnk = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                "Rpdf.lnk");
            WindowsShellRegistrar.CreateShortcut(desktopLnk, exePath, "Rpdf 哑光极简 PDF 阅读与编辑工具");
        }

        string startMenuDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            "Rpdf");
        WindowsShellRegistrar.CreateShortcut(Path.Combine(startMenuDir, "Rpdf.lnk"), exePath, "Rpdf 哑光极简 PDF 工具");

        // Uninstall registry entry
        using (var uninst = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Rpdf"))
        {
            uninst.SetValue("DisplayName", "Rpdf — 纯自研极简 PDF 工具");
            uninst.SetValue("DisplayVersion", "1.0.0");
            uninst.SetValue("Publisher", "Rpdf Project");
            uninst.SetValue("InstallLocation", installDir);
            uninst.SetValue("DisplayIcon", $"\"{exePath}\",0");
            uninst.SetValue("UninstallString", $"\"{uninstallerPath}\" /uninstall");
            uninst.SetValue("NoModify", 1, RegistryValueKind.DWord);
            uninst.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }

        // Default Associations & enterprise XML
        WindowsShellRegistrar.WriteDefaultAppAssociationsXml(installDir);
        if (setDefaultPdfReader)
        {
            WindowsShellRegistrar.RegisterFileAssociation(exePath, forceSetProgIdValue: true, alsoWriteMachineIfAdmin: IsAdministrator());
            if (launchSystemPrompt && !WindowsShellRegistrar.IsRpdfRegisteredDefaultForPdf())
            {
                WindowsShellRegistrar.TryLaunchSystemDefaultAppsPrompt();
            }
        }
    }

    public static void Uninstall()
    {
        string installDir = DefaultInstallDir;
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Rpdf"))
        {
            if (key?.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc))
                installDir = loc;
        }

        string exePath = InstalledExePath(installDir);
        WindowsShellRegistrar.UnregisterFileAssociation(exePath);

        try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Rpdf", false); } catch { }

        string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Rpdf.lnk");
        if (File.Exists(desktopLnk)) File.Delete(desktopLnk);

        string startMenuDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Rpdf");
        if (Directory.Exists(startMenuDir)) Directory.Delete(startMenuDir, recursive: true);

        if (Directory.Exists(installDir))
        {
            string? selfExe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(selfExe) &&
                selfExe.StartsWith(installDir, StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c timeout /t 2 /nobreak >nul & rmdir /s /q \"{installDir}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
            }
            else
            {
                Directory.Delete(installDir, recursive: true);
            }
        }
    }

    private static void RetryIo(Action action)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(300);
            }
        }
    }

    private static bool IsAdministrator()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
