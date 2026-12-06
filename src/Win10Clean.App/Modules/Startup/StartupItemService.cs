using System.Security;
using System.Text.Json;
using Microsoft.Win32;
using Win10Clean.App.Services;
using Win10Clean.Core.Startup;
using Win10Clean.Protocol;

namespace Win10Clean.App.Modules.Startup;

/// <summary>一个登录项（开机自启项）。</summary>
public sealed record StartupEntry(
    string Id,
    string Name,
    string Command,
    string Location,
    bool IsEnabled,
    bool IsReadOnly,
    string? Note);

/// <summary>开关一个登录项的结果。<see cref="Error"/> 是可以直接展示给用户的原因。</summary>
public sealed record StartupChangeResult(bool Applied, string? Error);

public interface IStartupItemService
{
    IReadOnlyList<StartupEntry> Scan();

    /// <summary>打开或关闭一个登录项。所有用户的登录项由后台服务写入。</summary>
    Task<StartupChangeResult> SetEnabledAsync(StartupEntry entry, bool enabled, CancellationToken ct);
}

/// <summary>
/// 读写开机自启项。开关状态记在 StartupApproved 里（和任务管理器同一份记录），
/// 所以在本程序里关掉的项，在任务管理器里也是关着的，反过来也一样。
/// </summary>
public sealed class StartupItemService(ServiceClient? client) : IStartupItemService
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedRunPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ApprovedFolderPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";
    private const string LegacyStoreFileName = "DisabledStartupItems.json";

    internal const string UserRunPrefix = "user-run:";
    internal const string MachineRunPrefix = "machine-run:";
    internal const string UserFolderPrefix = "user-folder:";
    internal const string MachineFolderPrefix = "machine-folder:";

    private const string UserLocation = "当前用户 · 注册表";
    private const string MachineLocation = "所有用户 · 注册表";
    private const string UserFolderLocation = "当前用户 · 启动文件夹";
    private const string MachineFolderLocation = "所有用户 · 启动文件夹";

    /// <summary>所有用户的登录项：有后台服务（系统权限）或当前进程已提权时才能改。</summary>
    private bool CanWriteMachine => client is not null || AppRuntime.IsElevated;

    public IReadOnlyList<StartupEntry> Scan()
    {
        MigrateLegacyBackups();

        var entries = new List<StartupEntry>();
        ReadRunKey(machine: false, entries);
        ReadRunKey(machine: true, entries);
        ReadStartupFolder(machine: false, entries);
        ReadStartupFolder(machine: true, entries);

        return entries
            .OrderBy(entry => entry.Location, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task<StartupChangeResult> SetEnabledAsync(StartupEntry entry, bool enabled, CancellationToken ct)
    {
        if (entry.IsReadOnly)
        {
            return new StartupChangeResult(false, "这一项由系统策略管理，不能在这里更改。");
        }

        if (!TryParseId(entry.Id, out var machine, out var folder, out var name))
        {
            return new StartupChangeResult(false, "无法识别这一项的类型，请重新扫描。");
        }

        if (!machine || AppRuntime.IsElevated)
        {
            return WriteApproved(machine, folder, name, enabled);
        }

        if (client is null)
        {
            return new StartupChangeResult(false, "“所有用户”的登录项需要管理员权限，而后台服务没有运行。请重新安装本软件，或以管理员身份运行后再试。");
        }

        var change = new StartupChange
        {
            Scope = "machine",
            Kind = folder ? "folder" : "run",
            Name = name,
            Enabled = enabled,
        };

        try
        {
            var result = await client.SetStartupAsync(change, ct).ConfigureAwait(false);
            return result.Applied
                ? new StartupChangeResult(true, null)
                : new StartupChangeResult(false, result.Message ?? "后台服务没有更改这一项。");
        }
        catch (Exception ex) when (ex is ServiceUnavailableException or ServiceConnectionException or ServerErrorException or OperationCanceledException)
        {
            return new StartupChangeResult(false, UserFacing.Describe(ex));
        }
    }

    private static StartupChangeResult WriteApproved(bool machine, bool folder, string name, bool enabled)
    {
        try
        {
            var hive = machine ? Registry.LocalMachine : Registry.CurrentUser;
            using var approved = hive.CreateSubKey(folder ? ApprovedFolderPath : ApprovedRunPath, writable: true);
            if (approved is null)
            {
                return new StartupChangeResult(false, "无法打开登录项的状态记录。");
            }

            approved.SetValue(name, StartupApproved.BuildValue(enabled), RegistryValueKind.Binary);
            return new StartupChangeResult(true, null);
        }
        catch (UnauthorizedAccessException)
        {
            return new StartupChangeResult(false, "没有权限更改这一项。更改“所有用户”的登录项需要管理员权限。");
        }
        catch (SecurityException)
        {
            return new StartupChangeResult(false, "没有权限更改这一项。");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
        {
            return new StartupChangeResult(false, "无法更改这一项，请重新扫描后再试。");
        }
    }

    private void ReadRunKey(bool machine, List<StartupEntry> entries)
    {
        var prefix = machine ? MachineRunPrefix : UserRunPrefix;
        var location = machine ? MachineLocation : UserLocation;
        var hive = machine ? Registry.LocalMachine : Registry.CurrentUser;
        var canWrite = !machine || CanWriteMachine;

        try
        {
            using var run = hive.OpenSubKey(RunPath);
            if (run is null)
            {
                return;
            }

            using var approved = hive.OpenSubKey(ApprovedRunPath);
            foreach (var name in run.GetValueNames())
            {
                if (name.Length == 0 ||
                    run.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string command ||
                    string.IsNullOrWhiteSpace(command))
                {
                    continue;
                }

                entries.Add(Create(prefix + name, FriendlyName(name), command, location, ApprovedState(approved, name), canWrite));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            // 这个位置读不了就不列出它的内容，不影响其它位置。
        }
    }

    private void ReadStartupFolder(bool machine, List<StartupEntry> entries)
    {
        var prefix = machine ? MachineFolderPrefix : UserFolderPrefix;
        var location = machine ? MachineFolderLocation : UserFolderLocation;
        var folder = Environment.GetFolderPath(machine
            ? Environment.SpecialFolder.CommonStartup
            : Environment.SpecialFolder.Startup);
        var canWrite = !machine || CanWriteMachine;

        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return;
        }

        try
        {
            using var approved = (machine ? Registry.LocalMachine : Registry.CurrentUser).OpenSubKey(ApprovedFolderPath);
            foreach (var file in Directory.GetFiles(folder))
            {
                // 启动文件夹里的 desktop.ini 之类的系统文件只是文件夹配置，不是程序。
                var attributes = File.GetAttributes(file);
                if ((attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                {
                    continue;
                }

                var fileName = Path.GetFileName(file);
                var name = fileName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? fileName[..^4] : fileName;
                entries.Add(Create(prefix + fileName, name, file, location, ApprovedState(approved, fileName), canWrite));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            // 同上，读不了的文件夹跳过。
        }
    }

    private static StartupEntry Create(
        string id,
        string name,
        string command,
        string location,
        StartupApprovedState state,
        bool canWrite)
    {
        // 改不了的时候先说清楚为什么，避免提示“可以在这里重新打开”却按不动。
        var note = !canWrite
            ? state switch
            {
                StartupApprovedState.DisabledByPolicy => "由系统策略强制关闭，不能在这里更改",
                StartupApprovedState.EnabledByPolicy => "由系统策略强制启用，不能在这里更改",
                StartupApprovedState.Disabled => "已关闭。更改“所有用户”的登录项需要后台服务",
                _ => "更改“所有用户”的登录项需要后台服务",
            }
            : state switch
            {
                StartupApprovedState.Disabled => "已关闭。在这里或任务管理器里都能重新打开",
                StartupApprovedState.DisabledByPolicy => "由系统策略强制关闭，不能在这里更改",
                StartupApprovedState.EnabledByPolicy => "由系统策略强制启用，不能在这里更改",
                _ => null,
            };

        return new StartupEntry(
            id,
            name,
            command,
            location,
            IsEnabled: state.IsEnabled(),
            IsReadOnly: state.IsPolicy() || !canWrite,
            note);
    }

    private static StartupApprovedState ApprovedState(RegistryKey? approved, string name) =>
        approved?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is byte[] bytes
            ? StartupApproved.Parse(bytes)
            : StartupApprovedState.Enabled;

    internal static bool TryParseId(string id, out bool machine, out bool folder, out string name)
    {
        machine = false;
        folder = false;
        name = string.Empty;

        if (id.StartsWith(MachineFolderPrefix, StringComparison.Ordinal))
        {
            machine = true;
            folder = true;
            name = id[MachineFolderPrefix.Length..];
        }
        else if (id.StartsWith(MachineRunPrefix, StringComparison.Ordinal))
        {
            machine = true;
            name = id[MachineRunPrefix.Length..];
        }
        else if (id.StartsWith(UserFolderPrefix, StringComparison.Ordinal))
        {
            folder = true;
            name = id[UserFolderPrefix.Length..];
        }
        else if (id.StartsWith(UserRunPrefix, StringComparison.Ordinal))
        {
            name = id[UserRunPrefix.Length..];
        }

        return name.Length > 0;
    }

    /// <summary>显示用的名字。浏览器等软件会在值名后面加一串哈希，去掉更好认；读写注册表时仍用真实值名。</summary>
    private static string FriendlyName(string name)
    {
        const int SuffixLength = 33;
        if (name.Length > SuffixLength && name[^SuffixLength] == '_' && IsHex(name.AsSpan(name.Length - 32)))
        {
            return name[..^SuffixLength];
        }

        return name;
    }

    private static bool IsHex(ReadOnlySpan<char> text)
    {
        foreach (var character in text)
        {
            if (!Uri.IsHexDigit(character))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 旧版本把禁用的项整条搬到自己的备份里，任务管理器看不到也就改不了。
    /// 升级后把它们放回原处，再按新做法记成“已关闭”，两个地方就能看到同一个状态。
    /// </summary>
    private static void MigrateLegacyBackups()
    {
        var path = Path.Combine(AppRuntime.DataDirectory, LegacyStoreFileName);
        if (!File.Exists(path))
        {
            return;
        }

        List<LegacySavedItem>? items;
        try
        {
            items = JsonSerializer.Deserialize<List<LegacySavedItem>>(
                File.ReadAllBytes(path),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return;
        }

        if (items is not { Count: > 0 })
        {
            TryDelete(path);
            return;
        }

        foreach (var item in items)
        {
            try
            {
                if (item.Id.StartsWith(UserRunPrefix, StringComparison.Ordinal))
                {
                    using var run = Registry.CurrentUser.OpenSubKey(RunPath, writable: true);
                    run?.SetValue(item.Name, item.Command, (RegistryValueKind)item.ValueKind);
                    using var approved = Registry.CurrentUser.CreateSubKey(ApprovedRunPath, writable: true);
                    approved?.SetValue(item.Name, StartupApproved.BuildValue(false), RegistryValueKind.Binary);
                }
                else if (item.Id.StartsWith(UserFolderPrefix, StringComparison.Ordinal) && item.BackupPath is not null)
                {
                    if (File.Exists(item.BackupPath) && !File.Exists(item.Command))
                    {
                        File.Move(item.BackupPath, item.Command);
                    }

                    using var approved = Registry.CurrentUser.CreateSubKey(ApprovedFolderPath, writable: true);
                    approved?.SetValue(Path.GetFileName(item.Command), StartupApproved.BuildValue(false), RegistryValueKind.Binary);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
            {
                // 迁移不了就留着备份文件，下次扫描再试。
                return;
            }
        }

        TryDelete(path);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // 删不掉也不影响功能。
        }
    }

    private sealed record LegacySavedItem(
        string Id,
        string Name,
        string Command,
        int ValueKind,
        string Location,
        string? BackupPath);
}
