using System.Security;
using Microsoft.Win32;
using Win10Clean.Core.Startup;
using Win10Clean.Protocol;

namespace Win10Clean.Service;

/// <summary>一次登录项开关的结果。</summary>
public sealed record StartupSetResult(bool Applied, string? Message);

/// <summary>
/// 打开或关闭一个登录项。做法和任务管理器一致：在 StartupApproved 里写一个二进制标记，
/// 不动 Run 注册表值和启动文件夹里的文件，所以两个地方看到的状态始终是同一个。
/// </summary>
public sealed class StartupApprovedStore
{
    internal const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string ApprovedRunPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    internal const string ApprovedFolderPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

    private const string UserScope = "user";
    private const string MachineScope = "machine";
    private const string RunKind = "run";
    private const string FolderKind = "folder";

    public StartupSetResult Set(StartupChange change)
    {
        if (!IsValid(change, out var reason))
        {
            return new StartupSetResult(false, reason);
        }

        var machine = string.Equals(change.Scope, MachineScope, StringComparison.Ordinal);
        var folder = string.Equals(change.Kind, FolderKind, StringComparison.Ordinal);
        var hive = machine ? Registry.LocalMachine : Registry.CurrentUser;

        try
        {
            // 只改“哪一项”，不改它的内容：确认这一项确实存在，避免凭空写出无意义的标记。
            if (!Exists(machine, folder, change.Name))
            {
                return new StartupSetResult(false, "这一项已经不在了，请重新扫描。");
            }

            using var approved = hive.CreateSubKey(folder ? ApprovedFolderPath : ApprovedRunPath, writable: true);
            if (approved is null)
            {
                return new StartupSetResult(false, "无法打开登录项的状态记录。");
            }

            approved.SetValue(change.Name, StartupApproved.BuildValue(change.Enabled), RegistryValueKind.Binary);
            return new StartupSetResult(true, null);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            return new StartupSetResult(false, "没有权限更改这一项。");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
        {
            return new StartupSetResult(false, "无法更改这一项，请重新扫描后再试。");
        }
    }

    /// <summary>StartupApproved 里的值固定 12 字节：状态标记 + 4 字节保留 + 8 字节时间戳。</summary>
    internal static bool IsValid(StartupChange change, out string? reason)
    {
        reason = null;
        var scope = change.Scope;
        var kind = change.Kind;
        var name = change.Name;

        if (!string.Equals(scope, UserScope, StringComparison.Ordinal) && !string.Equals(scope, MachineScope, StringComparison.Ordinal))
        {
            reason = "登录项的位置无效。";
            return false;
        }

        if (!string.Equals(kind, RunKind, StringComparison.Ordinal) && !string.Equals(kind, FolderKind, StringComparison.Ordinal))
        {
            reason = "登录项的类型无效。";
            return false;
        }

        // 值名只能是单独一项的名字：不能带路径分隔符，也不接受相对路径写法。
        if (name.Length == 0 ||
            name.Length > 512 ||
            name.IndexOfAny(['\\', '/', ':', '\0']) >= 0 ||
            name is "." or "..")
        {
            reason = "登录项的名称无效。";
            return false;
        }

        return true;
    }

    private static bool Exists(bool machine, bool folder, string name)
    {
        if (!folder)
        {
            using var run = (machine ? Registry.LocalMachine : Registry.CurrentUser).OpenSubKey(RunPath);
            return run?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string;
        }

        var startupFolder = Environment.GetFolderPath(machine
            ? Environment.SpecialFolder.CommonStartup
            : Environment.SpecialFolder.Startup);

        return startupFolder.Length > 0 && File.Exists(Path.Combine(startupFolder, name));
    }
}
