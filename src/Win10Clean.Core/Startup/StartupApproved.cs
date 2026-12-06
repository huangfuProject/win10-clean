namespace Win10Clean.Core.Startup;

/// <summary>一个登录项在 StartupApproved 里的状态。</summary>
public enum StartupApprovedState
{
    /// <summary>用户自己打开的（默认）。</summary>
    Enabled,

    /// <summary>用户（任务管理器或本程序）关掉的。</summary>
    Disabled,

    /// <summary>系统策略要求它启动。</summary>
    EnabledByPolicy,

    /// <summary>系统策略禁止它启动。</summary>
    DisabledByPolicy,
}

/// <summary>
/// Windows 把“关掉某个登录项”记录在 StartupApproved\Run 和 StartupApproved\StartupFolder 里，
/// 值是 12 个字节：第一个字节是状态标记，后面 4 个字节保留，最后 8 个字节是关闭时的时间（FILETIME）。
/// 任务管理器、本程序都读写这同一份记录，所以两边看到的状态一致。
/// </summary>
public static class StartupApproved
{
    public const int ValueLength = 12;

    public const byte EnabledMarker = 0x02;
    public const byte DisabledMarker = 0x03;
    public const byte EnabledByPolicyMarker = 0x06;
    public const byte DisabledByPolicyMarker = 0x07;

    /// <summary>生成写入注册表的值。</summary>
    public static byte[] BuildValue(bool enabled)
    {
        var value = new byte[ValueLength];
        value[0] = enabled ? EnabledMarker : DisabledMarker;
        if (!enabled)
        {
            BitConverter.TryWriteBytes(value.AsSpan(4), DateTime.UtcNow.ToFileTimeUtc());
        }

        return value;
    }

    /// <summary>解析已存在的值。读不到值时按“用户自己打开”处理，和 Windows 的默认行为一致。</summary>
    public static StartupApprovedState Parse(ReadOnlySpan<byte> value)
    {
        if (value.Length == 0)
        {
            return StartupApprovedState.Enabled;
        }

        return value[0] switch
        {
            DisabledMarker => StartupApprovedState.Disabled,
            EnabledByPolicyMarker => StartupApprovedState.EnabledByPolicy,
            DisabledByPolicyMarker => StartupApprovedState.DisabledByPolicy,
            _ => StartupApprovedState.Enabled,
        };
    }

    public static bool IsEnabled(this StartupApprovedState state) =>
        state is StartupApprovedState.Enabled or StartupApprovedState.EnabledByPolicy;

    /// <summary>由策略决定的状态不能在这个程序里改。</summary>
    public static bool IsPolicy(this StartupApprovedState state) =>
        state is StartupApprovedState.EnabledByPolicy or StartupApprovedState.DisabledByPolicy;
}
