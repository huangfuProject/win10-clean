using Microsoft.Win32;
using Win10Clean.Protocol;

namespace Win10Clean.Service;

public sealed record UninstallRemovalResult(bool Removed, string? Message);

/// <summary>
/// 删除一条卸载登记。程序已经卸载、却把登记留在注册表里时，控制面板里会一直显示一个卸载不掉的条目，
/// 这里把那条子键删掉。只接受 Uninstall 键正下方的子键，不接受任何其它路径。
/// </summary>
public sealed class UninstallRegistryStore
{
    private const string UninstallPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Wow6432UninstallPath = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

    public UninstallRemovalResult Remove(UninstallEntryRef entry)
    {
        if (!TryParse(entry, out var machine, out var parentPath, out var subKey, out var reason))
        {
            return new UninstallRemovalResult(false, reason);
        }

        try
        {
            using var parent = (machine ? Registry.LocalMachine : Registry.CurrentUser).OpenSubKey(parentPath, writable: true);
            if (parent is null)
            {
                return new UninstallRemovalResult(false, "找不到这条卸载登记。");
            }

            using (var key = parent.OpenSubKey(subKey))
            {
                // 只删“看起来是程序登记”的键，避免误删文件夹式的容器键。
                if (key?.GetValue("DisplayName") is not string)
                {
                    return new UninstallRemovalResult(false, "这条登记不是程序条目，已跳过。");
                }
            }

            parent.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
            return new UninstallRemovalResult(true, null);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new UninstallRemovalResult(false, "没有权限删除这条登记。");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
        {
            return new UninstallRemovalResult(false, "无法删除这条登记。");
        }
    }

    internal static bool TryParse(UninstallEntryRef entry, out bool machine, out string parentPath, out string subKey, out string? reason)
    {
        machine = !string.Equals(entry.Scope, "user", StringComparison.Ordinal);
        parentPath = string.Empty;
        subKey = string.Empty;
        reason = null;

        var path = entry.Path;
        string[] candidates = [UninstallPath, Wow6432UninstallPath];
        foreach (var candidate in candidates)
        {
            var prefix = candidate + "\\";
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var remainder = path[prefix.Length..];
            if (remainder.Length == 0 || remainder.Contains('\\', StringComparison.Ordinal) || remainder.Contains('\0'))
            {
                reason = "卸载登记的位置无效。";
                return false;
            }

            parentPath = candidate;
            subKey = remainder;
            return true;
        }

        reason = "卸载登记的位置无效。";
        return false;
    }
}
