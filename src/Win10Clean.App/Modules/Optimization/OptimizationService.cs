using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Win10Clean.App.Services;

namespace Win10Clean.App.Modules.Optimization;

/// <summary>一个优化项在当前系统上的状态。<see cref="IsApplied"/> 为 true 表示已经处于“优化后”的状态。</summary>
public sealed record OptimizationItem(
    string Id,
    string Title,
    string Description,
    string Category,
    bool IsApplied,
    bool IsReadOnly,
    string Effect,
    string? Note);

public interface IOptimizationService
{
    IReadOnlyList<OptimizationItem> Scan();

    /// <summary>应用或还原一个优化项。所有优化项都可以双向切换。</summary>
    bool TrySetApplied(string id, bool applied, out string? error);
}

/// <summary>一个优化项的定义：怎么读当前状态、怎么切换。</summary>
internal sealed class TweakDefinition(
    string id,
    string title,
    string description,
    string category,
    string effect,
    Func<bool> isApplied,
    Action<bool> apply,
    bool requiresElevation = false,
    string? note = null)
{
    public string Id { get; } = id;

    public string Title { get; } = title;

    public string Description { get; } = description;

    public string Category { get; } = category;

    public string Effect { get; } = effect;

    public string? Note { get; } = note;

    public bool RequiresElevation { get; } = requiresElevation;

    public bool IsApplied() => isApplied();

    public void Apply(bool applied) => apply(applied);
}

/// <summary>一条注册表设置：优化后的值，和 Windows 默认的值（null 表示默认不存在，还原时删除）。</summary>
internal sealed record RegistrySetting(bool Machine, string Path, string Name, RegistryValueKind Kind, object AppliedValue, object? DefaultValue);

/// <summary>优化项目录。每一项都是 Windows 上广为人知、可逆的设置，不包含任何不可逆的系统修改。</summary>
internal static class TweakCatalog
{
    public const string Performance = "性能";
    public const string Privacy = "隐私";
    public const string Convenience = "实用";

    public const string Now = "立即生效";
    public const string ExplorerRestart = "重启资源管理器后生效";

    private const string CurrentUserRoot = @"Software\Microsoft\Windows\CurrentVersion";
    private const string ContentDelivery = CurrentUserRoot + @"\ContentDeliveryManager";
    private const string Policies = @"SOFTWARE\Policies\Microsoft\Windows";

    private static readonly bool IsWindows11 = Environment.OSVersion.Version.Build >= 22000;

    public static IReadOnlyList<TweakDefinition> All { get; } = new TweakDefinition[]
    {
        Reg("visual.transparency", "关闭透明效果", "窗口和开始菜单不再使用半透明的亚克力/云母效果，老电脑上更流畅。", Performance, Now,
            new RegistrySetting(false, CurrentUserRoot + @"\Themes\Personalize", "EnableTransparency", RegistryValueKind.DWord, 0, 1)),

        new TweakDefinition("visual.animation", "关闭窗口和菜单动画", "去掉窗口最小化、最大化和菜单弹出时的动画，界面响应更快。不影响字体平滑。", Performance, Now,
            () => !NativeMethods.AreAnimationsEnabled(),
            enabled => NativeMethods.SetAnimations(!enabled)),

        Reg("performance.gamedvr", "关闭游戏录制和游戏栏", "关闭 Xbox Game Bar 的后台录制，玩游戏时减少卡顿和磁盘占用。", Performance, Now,
            new RegistrySetting(false, @"System\GameConfigStore", "GameDVR_Enabled", RegistryValueKind.DWord, 0, 1),
            new RegistrySetting(false, CurrentUserRoot + @"\GameDVR", "AppCaptureEnabled", RegistryValueKind.DWord, 0, 1)),

        new TweakDefinition("performance.power", "电源计划设为高性能", "让处理器优先保证性能而不是省电。", Performance, Now,
            PowerPlan.IsHighPerformance,
            PowerPlan.SetHighPerformance,
            note: "笔记本使用电池时会更快耗电"),

        Reg("storage.sense", "开启存储感知", "让 Windows 自动清理临时文件，保持磁盘空间充足。", Convenience, Now,
            new RegistrySetting(false, CurrentUserRoot + @"\StorageSense\Parameters\StoragePolicy", "01", RegistryValueKind.DWord, 1, 0)),

        Reg("explorer.thispc", "资源管理器打开到“此电脑”", "打开资源管理器时直接显示各个磁盘，而不是“快速访问”。", Convenience, ExplorerRestart,
            new RegistrySetting(false, CurrentUserRoot + @"\Explorer\Advanced", "LaunchTo", RegistryValueKind.DWord, 1, 2)),

        new TweakDefinition("explorer.classicmenu", "使用旧版右键菜单", "右键菜单直接显示全部命令，不用再点“显示更多选项”。", Convenience, ExplorerRestart,
            ClassicContextMenu.IsEnabled,
            ClassicContextMenu.Set),

        Reg("privacy.adid", "关闭广告标识符", "应用不能再据此向你推送个性化广告。", Privacy, Now,
            new RegistrySetting(false, CurrentUserRoot + @"\AdvertisingInfo", "Enabled", RegistryValueKind.DWord, 0, 1)),

        Reg("privacy.suggestions", "关闭提示、建议和推广内容", "关掉开始菜单、锁屏和“设置”里出现的建议应用、提示和推广内容。", Privacy, Now,
            new RegistrySetting(false, ContentDelivery, "SubscribedContent-338387Enabled", RegistryValueKind.DWord, 0, 1),
            new RegistrySetting(false, ContentDelivery, "SubscribedContent-338388Enabled", RegistryValueKind.DWord, 0, 1),
            new RegistrySetting(false, ContentDelivery, "SubscribedContent-338389Enabled", RegistryValueKind.DWord, 0, 1),
            new RegistrySetting(false, ContentDelivery, "SubscribedContent-338393Enabled", RegistryValueKind.DWord, 0, 1),
            new RegistrySetting(false, ContentDelivery, "SubscribedContent-310093Enabled", RegistryValueKind.DWord, 0, 1),
            new RegistrySetting(false, ContentDelivery, "RotatingLockScreenOverlayEnabled", RegistryValueKind.DWord, 0, 1),
            new RegistrySetting(false, ContentDelivery, "SoftLandingEnabled", RegistryValueKind.DWord, 0, 1),
            new RegistrySetting(false, ContentDelivery, "SystemPaneSuggestionsEnabled", RegistryValueKind.DWord, 0, 1)),

        Reg("privacy.websearch", "关闭开始菜单的网页搜索结果", "在开始菜单里搜索时不再把关键词发给必应，结果只来自本机。", Privacy, Now,
            new RegistrySetting(false, CurrentUserRoot + @"\Search", "BingSearchEnabled", RegistryValueKind.DWord, 0, 1),
            new RegistrySetting(false, CurrentUserRoot + @"\Search", "CortanaConsent", RegistryValueKind.DWord, 0, 1)),

        Reg("privacy.tips", "关闭“Windows 使用建议”", "系统不再弹出使用技巧和功能推广。", Privacy, Now,
            new RegistrySetting(false, CurrentUserRoot + @"\UserProfileEngagement", "ScoobeSystemSettingEnabled", RegistryValueKind.DWord, 0, 1)),

        Reg("privacy.backgroundapps", "关闭应用后台运行", "阻止商店应用在后台运行和推送。仅 Windows 10 有效。", Privacy, Now,
            new RegistrySetting(false, CurrentUserRoot + @"\BackgroundAccessApplications", "GlobalUserDisabled", RegistryValueKind.DWord, 1, 0)),

        Reg("privacy.activityhistory", "关闭活动历史记录", "不再收集你使用了哪些文件和应用的“时间线”记录。", Privacy, Now,
            new RegistrySetting(true, Policies + @"\System", "EnableActivityFeed", RegistryValueKind.DWord, 0, null),
            new RegistrySetting(true, Policies + @"\System", "PublishUserActivities", RegistryValueKind.DWord, 0, null),
            new RegistrySetting(true, Policies + @"\System", "UploadUserActivities", RegistryValueKind.DWord, 0, null)),

        Reg("privacy.telemetry", "把遥测降到最低", "把诊断数据收集设为“必需”。家庭版最低只能到“基本”，这项在家庭版上变化不大。", Privacy, Now,
            new RegistrySetting(true, Policies + @"\DataCollection", "AllowTelemetry", RegistryValueKind.DWord, 1, null)),

        Reg("privacy.deliveryoptimization", "更新只在本局域网内共享", "Windows 更新的传递优化不再把更新包上传给互联网上的其他电脑。", Privacy, Now,
            new RegistrySetting(true, Policies + @"\DeliveryOptimization", "DODownloadMode", RegistryValueKind.DWord, 1, null)),
    }
    .Where(tweak => tweak.Id != "explorer.classicmenu" || IsWindows11)
    .ToList();

    private static TweakDefinition Reg(string id, string title, string description, string category, string effect, params RegistrySetting[] settings) =>
        new(id, title, description, category, effect,
            () => settings.All(ReadsApplied),
            applied =>
            {
                foreach (var setting in settings)
                {
                    Write(setting, applied);
                }
            },
            settings.Any(setting => setting.Machine));

    private static bool ReadsApplied(RegistrySetting setting)
    {
        try
        {
            using var key = (setting.Machine ? Registry.LocalMachine : Registry.CurrentUser).OpenSubKey(setting.Path);
            var current = key?.GetValue(setting.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            return Same(current, setting.AppliedValue);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            return false;
        }
    }

    private static void Write(RegistrySetting setting, bool applied)
    {
        using var key = (setting.Machine ? Registry.LocalMachine : Registry.CurrentUser).CreateSubKey(setting.Path, writable: true)
            ?? throw new UnauthorizedAccessException("无法写入注册表。");
        var value = applied ? setting.AppliedValue : setting.DefaultValue;
        if (value is null)
        {
            key.DeleteValue(setting.Name, throwOnMissingValue: false);
        }
        else
        {
            key.SetValue(setting.Name, value, setting.Kind);
        }
    }

    // 注册表里的整数读出来可能是 int 也可能是 long，统一换算后再比较。
    private static bool Same(object? current, object expected)
    {
        if (current is null)
        {
            return false;
        }

        if (expected is int or long)
        {
            try
            {
                return Convert.ToInt64(current, CultureInfo.InvariantCulture) == Convert.ToInt64(expected, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException)
            {
                return false;
            }
        }

        return string.Equals(Convert.ToString(current, CultureInfo.InvariantCulture) as string, expected as string, StringComparison.Ordinal);
    }
}

internal static class NativeMethods
{
    private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;
    private const uint SPI_SETCLIENTAREAANIMATION = 0x1043;
    private const uint SPI_GETMENUANIMATION = 0x1002;
    private const uint SPI_SETMENUANIMATION = 0x1003;
    private const uint SPIF_UPDATEINIFILE = 0x0001;
    private const uint SPIF_SENDCHANGE = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, ref int value, uint update);

    public static bool AreAnimationsEnabled()
    {
        var value = 0;
        SystemParametersInfo(SPI_GETCLIENTAREAANIMATION, 0, ref value, 0);
        return value != 0;
    }

    public static void SetAnimations(bool enabled)
    {
        var value = enabled ? 1 : 0;
        var flags = SPIF_UPDATEINIFILE | SPIF_SENDCHANGE;
        var ok = SystemParametersInfo(SPI_SETCLIENTAREAANIMATION, 0, ref value, flags)
                 & SystemParametersInfo(SPI_SETMENUANIMATION, 0, ref value, flags);
        if (!ok)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
    }
}

/// <summary>通过 powercfg 切换电源计划。当前用户就能切换，不需要管理员权限。</summary>
internal static class PowerPlan
{
    private const string HighPerformanceScheme = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    private const string BalancedScheme = "381b4222-f694-41f0-9685-ff5bb260df2e";

    public static bool IsHighPerformance() =>
        Run("/getactivescheme") is { } result && result.Output.Contains(HighPerformanceScheme, StringComparison.OrdinalIgnoreCase);

    public static void SetHighPerformance(bool enabled)
    {
        var scheme = enabled ? HighPerformanceScheme : BalancedScheme;
        if (Run($"/setactive {scheme}") is not { ExitCode: 0 })
        {
            throw new InvalidOperationException("这台电脑上没有可用的“高性能”电源计划。");
        }
    }

    private static (int ExitCode, string Output)? Run(string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "powercfg.exe"),
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            });
            if (process is null)
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);
            return (process.ExitCode, output);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}

/// <summary>Windows 11 的旧版右键菜单：建一个空的 COM 注册项即可，删除它就恢复。</summary>
internal static class ClassicContextMenu
{
    private const string KeyPath = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
        return key?.GetValue(null) is string value && value.Length == 0;
    }

    public static void Set(bool enabled)
    {
        if (enabled)
        {
            using var key = Registry.CurrentUser.CreateSubKey(KeyPath, writable: true)
                ?? throw new UnauthorizedAccessException("无法写入注册表。");
            key.SetValue(null, string.Empty, RegistryValueKind.String);
            return;
        }

        Registry.CurrentUser.DeleteSubKeyTree(KeyPath, throwOnMissingSubKey: false);
    }
}

public sealed class OptimizationService : IOptimizationService
{
    public IReadOnlyList<OptimizationItem> Scan() =>
        TweakCatalog.All
            .Select(tweak => new OptimizationItem(
                tweak.Id,
                tweak.Title,
                tweak.Description,
                tweak.Category,
                tweak.IsApplied(),
                tweak.RequiresElevation && !AppRuntime.IsElevated,
                tweak.Effect,
                tweak.Note))
            .ToList();

    public bool TrySetApplied(string id, bool applied, out string? error)
    {
        var tweak = TweakCatalog.All.FirstOrDefault(candidate => candidate.Id == id);
        if (tweak is null)
        {
            error = "找不到这个优化项，请重新扫描。";
            return false;
        }

        if (tweak.RequiresElevation && !AppRuntime.IsElevated)
        {
            error = "这项优化需要以管理员身份运行。";
            return false;
        }

        try
        {
            tweak.Apply(applied);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            error = "无法应用这项优化：可能没有权限，或者这项设置在当前系统上不可用。";
            return false;
        }
    }
}
