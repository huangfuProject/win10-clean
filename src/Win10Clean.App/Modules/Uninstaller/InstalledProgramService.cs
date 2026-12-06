using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;
using Win10Clean.App.Services;
using Win10Clean.Protocol;

namespace Win10Clean.App.Modules.Uninstaller;

public sealed record InstalledProgram(
    string RegistryPath,
    string Name,
    string? Publisher,
    string? Version,
    string? InstallLocation,
    string? DisplayIcon,
    long? EstimatedBytes,
    DateTime? InstallDate,
    string? UninstallString);

public interface IInstalledProgramService
{
    IReadOnlyList<InstalledProgram> Scan();

    /// <summary>删除一条已经失效的卸载登记。所有用户的登记由后台服务删除。</summary>
    Task<(bool Removed, string? Error)> RemoveRegistrationAsync(InstalledProgram program, CancellationToken ct);
}

public sealed class InstalledProgramService(ServiceClient? client) : IInstalledProgramService
{
    private const string UninstallPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Wow6432NodeUninstallPath = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

    private const string MachineHiveName = "HKEY_LOCAL_MACHINE\\";
    private const string UserHiveName = "HKEY_CURRENT_USER\\";

    public IReadOnlyList<InstalledProgram> Scan()
    {
        var programs = new List<InstalledProgram>();
        ReadUninstallKeys(Registry.LocalMachine, UninstallPath, programs);
        ReadUninstallKeys(Registry.LocalMachine, Wow6432NodeUninstallPath, programs);
        ReadUninstallKeys(Registry.CurrentUser, UninstallPath, programs);
        return programs
            .GroupBy(program => program.RegistryPath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(program => program.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task<(bool Removed, string? Error)> RemoveRegistrationAsync(InstalledProgram program, CancellationToken ct)
    {
        if (!TryParseRegistryPath(program.RegistryPath, out var machine, out var relativePath))
        {
            return (false, "无法识别这条登记的位置。");
        }

        if (!machine || AppRuntime.IsElevated)
        {
            return DeleteRegistration(machine, relativePath);
        }

        if (client is null)
        {
            return (false, "删除“所有用户”的卸载登记需要管理员权限，而后台服务没有运行。");
        }

        try
        {
            var result = await client.RemoveUninstallEntryAsync(
                new UninstallEntryRef { Scope = "machine", Path = relativePath },
                ct).ConfigureAwait(false);

            return result.Removed
                ? (true, null)
                : (false, result.Message ?? "后台服务没有删除这条登记。");
        }
        catch (Exception ex) when (ex is ServiceUnavailableException or ServiceConnectionException or ServerErrorException or OperationCanceledException)
        {
            return (false, UserFacing.Describe(ex));
        }
    }

    /// <summary>登记还在不在。卸载向导关掉之后用它判断卸载是否真的完成。</summary>
    internal static bool RegistrationExists(InstalledProgram program)
    {
        if (!TryParseRegistryPath(program.RegistryPath, out var machine, out var relativePath))
        {
            return false;
        }

        try
        {
            using var key = (machine ? Registry.LocalMachine : Registry.CurrentUser).OpenSubKey(relativePath);
            return key is not null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return true;
        }
    }

    internal static bool TryParseRegistryPath(string registryPath, out bool machine, out string relativePath)
    {
        machine = false;
        relativePath = string.Empty;

        if (registryPath.StartsWith(MachineHiveName, StringComparison.OrdinalIgnoreCase))
        {
            machine = true;
            relativePath = registryPath[MachineHiveName.Length..];
            return relativePath.Length > 0;
        }

        if (registryPath.StartsWith(UserHiveName, StringComparison.OrdinalIgnoreCase))
        {
            relativePath = registryPath[UserHiveName.Length..];
            return relativePath.Length > 0;
        }

        return false;
    }

    private static (bool Removed, string? Error) DeleteRegistration(bool machine, string relativePath)
    {
        try
        {
            using var parent = (machine ? Registry.LocalMachine : Registry.CurrentUser).OpenSubKey(
                Path.GetDirectoryName(relativePath) ?? string.Empty,
                writable: true);

            if (parent is null)
            {
                return (false, "找不到这条卸载登记。");
            }

            parent.DeleteSubKeyTree(Path.GetFileName(relativePath), throwOnMissingSubKey: false);
            return (true, null);
        }
        catch (UnauthorizedAccessException)
        {
            return (false, "没有权限删除这条登记。");
        }
        catch (System.Security.SecurityException)
        {
            return (false, "没有权限删除这条登记。");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            return (false, "无法删除这条登记。");
        }
    }

    private static void ReadUninstallKeys(RegistryKey hive, string path, List<InstalledProgram> programs)
    {
        try
        {
            using var uninstall = hive.OpenSubKey(path);
            if (uninstall is null)
            {
                return;
            }

            foreach (var subKeyName in uninstall.GetSubKeyNames())
            {
                try
                {
                    using var key = uninstall.OpenSubKey(subKeyName);
                    if (key?.GetValue("DisplayName") is not string name || string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    // 系统组件和补丁不在卸载器里列出，和“设置 → 应用”保持一致。
                    if (key.GetValue("SystemComponent") is int systemComponent && systemComponent == 1)
                    {
                        continue;
                    }

                    if (key.GetValue("ParentKeyName") is not null)
                    {
                        continue;
                    }

                    programs.Add(new InstalledProgram(
                        RegistryPath: hive.Name + "\\" + path + "\\" + subKeyName,
                        Name: name.Trim(),
                        Publisher: key.GetValue("Publisher") as string,
                        Version: key.GetValue("DisplayVersion") as string,
                        InstallLocation: key.GetValue("InstallLocation") as string,
                        DisplayIcon: key.GetValue("DisplayIcon") as string,
                        EstimatedBytes: key.GetValue("EstimatedSize") is int sizeKb && sizeKb > 0 ? sizeKb * 1024L : null,
                        InstallDate: ParseInstallDate(key.GetValue("InstallDate") as string),
                        UninstallString: key.GetValue("UninstallString") as string));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
                {
                    // 单个键读不了就跳过。
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            // 这个根键读不了就不列出它的内容。
        }
    }

    private static DateTime? ParseInstallDate(string? text) =>
        DateTime.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    /// <summary>把登记的卸载命令拆成“程序 + 参数”。</summary>
    internal static (string FileName, string Arguments) SplitCommand(string command)
    {
        var text = command.Trim();
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            if (end > 1)
            {
                return (text[1..end], text[(end + 1)..].Trim());
            }
        }

        var exeIndex = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIndex > 0)
        {
            return (text[..(exeIndex + 4)], text[(exeIndex + 4)..].Trim());
        }

        var spaceIndex = text.IndexOf(' ');
        return spaceIndex > 0 ? (text[..spaceIndex], text[(spaceIndex + 1)..]) : (text, string.Empty);
    }
}
