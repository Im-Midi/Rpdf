using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.Win32;

namespace Rpdf.Core.SystemIntegration;

public static class WindowsShellRegistrar
{
    public const string ProgId = "Rpdf.Document";
    public const string AppRegKeyName = "Rpdf";

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    private const int SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNF_IDLIST = 0x0000;

    public static void RegisterFileAssociation(string exePath, bool forceSetProgIdValue = true, bool alsoWriteMachineIfAdmin = false)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            throw new FileNotFoundException("找不到 Rpdf 主程序路径。", exePath);

        RegisterInHive(Registry.CurrentUser, @"Software\Classes", @"Software", exePath, forceSetProgIdValue);

        if (alsoWriteMachineIfAdmin)
        {
            try
            {
                RegisterInHive(Registry.LocalMachine, @"SOFTWARE\Classes", @"SOFTWARE", exePath, forceSetProgIdValue);
            }
            catch
            {
                // Ignore if not running elevated
            }
        }

        SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
    }

    private static void RegisterInHive(RegistryKey root, string classesRoot, string softwareRoot, string exePath, bool forceSetDefault)
    {
        using (var progKey = root.CreateSubKey($@"{classesRoot}\{ProgId}"))
        {
            progKey.SetValue("", "PDF 文档 (Rpdf)");
            progKey.SetValue("FriendlyTypeName", "PDF 文档 (Rpdf)");
            using var iconKey = progKey.CreateSubKey("DefaultIcon");
            iconKey.SetValue("", $"\"{exePath}\",0");

            using var openCmd = progKey.CreateSubKey(@"shell\open\command");
            openCmd.SetValue("", $"\"{exePath}\" \"%1\"");

            using var printCmd = progKey.CreateSubKey(@"shell\print\command");
            printCmd.SetValue("", $"\"{exePath}\" /p \"%1\"");

            using var printToCmd = progKey.CreateSubKey(@"shell\printto\command");
            printToCmd.SetValue("", $"\"{exePath}\" /pt \"%1\" \"%2\"");
        }

        using (var extKey = root.CreateSubKey($@"{classesRoot}\.pdf"))
        {
            if (forceSetDefault)
                extKey.SetValue("", ProgId);
            using var owp = extKey.CreateSubKey("OpenWithProgids");
            owp.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.None);
        }

        string exeName = Path.GetFileName(exePath);
        using (var appKey = root.CreateSubKey($@"{classesRoot}\Applications\{exeName}"))
        {
            appKey.SetValue("FriendlyAppName", "Rpdf 阅读与编辑工具");
            using var st = appKey.CreateSubKey("SupportedTypes");
            st.SetValue(".pdf", string.Empty);
            using var cmd = appKey.CreateSubKey(@"shell\open\command");
            cmd.SetValue("", $"\"{exePath}\" \"%1\"");
        }

        string capPath = $@"{softwareRoot}\Rpdf\Capabilities";
        using (var capKey = root.CreateSubKey(capPath))
        {
            capKey.SetValue("ApplicationName", "Rpdf");
            capKey.SetValue("ApplicationDescription", "纯自研哑光肤感 PDF 阅读、Word 修改、Excel 转换与打印工具");
            using var assoc = capKey.CreateSubKey("FileAssociations");
            assoc.SetValue(".pdf", ProgId);
        }

        using (var regApps = root.CreateSubKey($@"{softwareRoot}\RegisteredApplications"))
        {
            regApps.SetValue(AppRegKeyName, capPath);
        }
    }

    public static void UnregisterFileAssociation(string exePath)
    {
        TryDeleteTree(Registry.CurrentUser, $@"Software\Classes\{ProgId}");
        TryDeleteTree(Registry.CurrentUser, @"Software\Rpdf");
        string exeName = Path.GetFileName(exePath);
        TryDeleteTree(Registry.CurrentUser, $@"Software\Classes\Applications\{exeName}");

        using (var regApps = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications", writable: true))
            regApps?.DeleteValue(AppRegKeyName, throwOnMissingValue: false);

        using (var owp = Registry.CurrentUser.OpenSubKey(@"Software\Classes\.pdf\OpenWithProgids", writable: true))
            owp?.DeleteValue(ProgId, throwOnMissingValue: false);

        using (var pdfKey = Registry.CurrentUser.OpenSubKey(@"Software\Classes\.pdf", writable: true))
        {
            if (pdfKey?.GetValue("") as string == ProgId)
                pdfKey.DeleteValue("", throwOnMissingValue: false);
        }

        SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
    }

    public static bool IsRpdfRegisteredDefaultForPdf()
    {
        try
        {
            using var uc = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.pdf\UserChoice");
            string? progId = uc?.GetValue("ProgId") as string;
            if (!string.IsNullOrEmpty(progId))
                return string.Equals(progId, ProgId, StringComparison.OrdinalIgnoreCase);

            using var hkcrPdf = Registry.ClassesRoot.OpenSubKey(".pdf");
            return string.Equals(hkcrPdf?.GetValue("") as string, ProgId, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryLaunchSystemDefaultAppsPrompt()
    {
        try
        {
            // Try official WinRT/COM IApplicationAssociationRegistrationUI first
            if (TryShowAppAssocUI("Rpdf"))
                return true;

            Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryShowAppAssocUI(string appName)
    {
        try
        {
            Guid clsid = new("1968106d-f3b5-44cf-890e-116fcb9ecef1");
            Guid iid = new("1f76a169-f994-40ac-8fc8-0959e8874710");
            Type? t = Type.GetTypeFromCLSID(clsid);
            if (t == null) return false;
            object? obj = Activator.CreateInstance(t);
            if (obj == null) return false;
            try
            {
                // IApplicationAssociationRegistrationUI::LaunchAdvancedAssociationUI(LPCWSTR pszAppRegistryName)
                IntPtr unk = Marshal.GetIUnknownForObject(obj);
                try
                {
                    int hr = Marshal.QueryInterface(unk, in iid, out IntPtr pUi);
                    if (hr == 0 && pUi != IntPtr.Zero)
                    {
                        try
                        {
                            unsafe
                            {
                                IntPtr vtbl = *(IntPtr*)pUi;
                                var launch = (delegate* unmanaged[Stdcall]<IntPtr, char*, int>)*((IntPtr*)vtbl + 3);
                                fixed (char* pApp = appName)
                                {
                                    hr = launch(pUi, pApp);
                                    return hr >= 0;
                                }
                            }
                        }
                        finally
                        {
                            Marshal.Release(pUi);
                        }
                    }
                }
                finally
                {
                    Marshal.Release(unk);
                }
            }
            finally
            {
                if (Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj);
            }
        }
        catch
        {
            // Fallback to ms-settings:defaultapps
        }
        return false;
    }

    public static string WriteDefaultAppAssociationsXml(string directory)
    {
        Directory.CreateDirectory(directory);
        string xmlPath = Path.Combine(directory, "DefaultAppAssociations.xml");
        string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <DefaultAssociations>
              <Association Identifier=".pdf" ProgId="Rpdf.Document" ApplicationName="Rpdf" />
            </DefaultAssociations>
            """;
        File.WriteAllText(xmlPath, xml, Encoding.UTF8);
        return xmlPath;
    }

    public static void CreateShortcut(string shortcutPath, string targetPath, string description)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(shortcutPath)!);
        var link = (IShellLinkW)new CShellLink();
        link.SetPath(targetPath);
        link.SetWorkingDirectory(Path.GetDirectoryName(targetPath)!);
        link.SetDescription(description);
        link.SetIconLocation(targetPath, 0);
        ((IPersistFile)link).Save(shortcutPath, false);
        if (Marshal.IsComObject(link))
            Marshal.ReleaseComObject(link);
    }

    private static void TryDeleteTree(RegistryKey root, string subKey)
    {
        try { root.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false); } catch { }
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class CShellLink { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}
