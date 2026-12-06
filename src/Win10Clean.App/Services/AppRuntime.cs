using System.Diagnostics;
using System.Security.Principal;

namespace Win10Clean.App.Services;

/// <summary>进程级的只读信息与轻量的系统集成。</summary>
public static class AppRuntime
{
    private static readonly Lazy<bool> Elevated = new(() =>
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            return identity.Owner == administrators || new WindowsPrincipal(identity).IsInRole(administrators);
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    });

    /// <summary>当前进程是不是已提权的管理员。未提权的管理员账户在这里算 false。</summary>
    public static bool IsElevated => Elevated.Value;

    /// <summary>当前用户的本地数据目录（禁用项备份、本地回退用的隔离区）。</summary>
    public static string DataDirectory
    {
        get
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Win10Clean");
            Directory.CreateDirectory(directory);
            return directory;
        }
    }

    public static string Version =>
        typeof(AppRuntime).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>在资源管理器里打开目录，或定位到某个文件。</summary>
    public static void OpenLocation(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            else if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{path}\"", UseShellExecute = true });
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            // 路径打不开时静默忽略，不影响主流程。
        }
    }
}
