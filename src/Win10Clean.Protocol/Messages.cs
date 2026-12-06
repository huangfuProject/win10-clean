using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Win10Clean.Protocol;

/// <summary>协议两端的 JSON 设置必须完全一致，所以只在这里定义一份。</summary>
public static class ProtocolJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        // 消息只在本地管道里传输、不会进入 HTML 页面，不需要把中文转成 \uXXXX。
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// <summary>客户端可以发起的动作。协议里没有、也永远不应该有“任意路径”这种参数。</summary>
public static class RequestActions
{
    public const string Ping = "ping";
    public const string Scan = "scan";
    public const string Clean = "clean";
    public const string Quarantine = "quarantine";

    /// <summary>打开或关闭一个登录项。所有用户的登录项写在 HKLM 里，只有服务有权限。</summary>
    public const string StartupSet = "startupSet";

    /// <summary>删除一条已经失效的卸载登记（程序卸载后留下的壳）。</summary>
    public const string RemoveUninstallEntry = "removeUninstallEntry";
}

public sealed record ClientRequest
{
    public string RequestId { get; init; } = string.Empty;

    public string Action { get; init; } = string.Empty;

    public string[]? CategoryIds { get; init; }

    /// <summary>登录项开关请求。协议只接受位置、值名和开关状态，不接受命令内容。</summary>
    public StartupChange? Startup { get; init; }

    /// <summary>要删除的卸载登记。</summary>
    public UninstallEntryRef? UninstallEntry { get; init; }
}

/// <summary>
/// 一条卸载登记的位置。<see cref="Path"/> 只允许是 Uninstall 键下面的一个子键，
/// 服务端会校验前缀，绝不接受任意注册表路径。
/// </summary>
public sealed record UninstallEntryRef
{
    /// <summary>user 或 machine。</summary>
    public string Scope { get; init; } = "machine";

    /// <summary>相对 HKEY_LOCAL_MACHINE / HKEY_CURRENT_USER 的路径。</summary>
    public string Path { get; init; } = string.Empty;
}

/// <summary>
/// 一次登录项开关请求。<see cref="Scope"/> 是 user 或 machine，<see cref="Kind"/> 是 run 或 folder；
/// <see cref="Name"/> 是注册表值名或启动文件夹里的文件名，用来定位“哪一项”，不能当作路径使用。
/// </summary>
public sealed record StartupChange
{
    public string Scope { get; init; } = "user";

    public string Kind { get; init; } = "run";

    public string Name { get; init; } = string.Empty;

    public bool Enabled { get; init; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(ProgressMessage), "progress")]
[JsonDerivedType(typeof(ScanCompletedMessage), "scanCompleted")]
[JsonDerivedType(typeof(CleanCompletedMessage), "cleanCompleted")]
[JsonDerivedType(typeof(QuarantineSummaryMessage), "quarantineSummary")]
[JsonDerivedType(typeof(StartupSetMessage), "startupSet")]
[JsonDerivedType(typeof(UninstallEntryMessage), "uninstallEntry")]
[JsonDerivedType(typeof(PongMessage), "pong")]
[JsonDerivedType(typeof(ErrorMessage), "error")]
public abstract record ServerMessage
{
    public string RequestId { get; init; } = string.Empty;
}

/// <summary>操作过程中的进度。连接断开时服务端会中止对应的操作，所以取消不需要单独的消息。</summary>
public sealed record ProgressMessage : ServerMessage
{
    public string Stage { get; init; } = string.Empty;

    public string CategoryId { get; init; } = string.Empty;

    public long FilesScanned { get; init; }

    public long BytesScanned { get; init; }
}

public sealed record CategoryReport
{
    public string CategoryId { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public string IconGlyph { get; init; } = string.Empty;

    /// <summary>user 或 machine。machine 类别的清理要求客户端已提权。</summary>
    public string Scope { get; init; } = string.Empty;

    /// <summary>实际扫描到的目录，供用户在资源管理器中查看。</summary>
    public IReadOnlyList<string> Roots { get; init; } = [];

    public long Bytes { get; init; }

    public long Files { get; init; }

    public string? Warning { get; init; }
}

public sealed record ScanCompletedMessage : ServerMessage
{
    public IReadOnlyList<CategoryReport> Categories { get; init; } = [];

    public long TotalBytes { get; init; }

    public long TotalFiles { get; init; }

    public long ElapsedMilliseconds { get; init; }

    public bool IsElevated { get; init; }
}

public sealed record CategoryCleanReport
{
    public string CategoryId { get; init; } = string.Empty;

    public long CleanedFiles { get; init; }

    public long CleanedBytes { get; init; }

    public long SkippedLocked { get; init; }
}

public sealed record CleanCompletedMessage : ServerMessage
{
    public IReadOnlyList<CategoryCleanReport> Categories { get; init; } = [];

    public long CleanedFiles { get; init; }

    public long CleanedBytes { get; init; }

    public long SkippedLocked { get; init; }

    public string QuarantineBatchId { get; init; } = string.Empty;

    public long ElapsedMilliseconds { get; init; }
}

public sealed record QuarantineSummaryMessage : ServerMessage
{
    public int BatchCount { get; init; }

    public int EntryCount { get; init; }

    public long Bytes { get; init; }

    public int RetentionDays { get; init; }
}

/// <summary>登录项开关的结果。<see cref="Applied"/> 为 false 时 <see cref="Message"/> 是给用户看的原因。</summary>
public sealed record StartupSetMessage : ServerMessage
{
    public string Scope { get; init; } = string.Empty;

    public string Kind { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public bool Enabled { get; init; }

    public bool Applied { get; init; }

    public string? Message { get; init; }
}

/// <summary>删除卸载登记的结果。</summary>
public sealed record UninstallEntryMessage : ServerMessage
{
    public bool Removed { get; init; }

    public string? Message { get; init; }
}

public sealed record PongMessage : ServerMessage
{
    public string ServiceVersion { get; init; } = string.Empty;

    public long ElapsedMilliseconds { get; init; }
}

/// <summary>可预期的错误。<see cref="Code"/> 是稳定的错误码，<see cref="Message"/> 可以直接展示给用户。</summary>
public sealed record ErrorMessage : ServerMessage
{
    public string Code { get; init; } = string.Empty;

    public string Message { get; init; } = string.Empty;
}

public static class ServerMessageExtensions
{
    /// <summary>收到这类消息后，一次请求就结束了。</summary>
    public static bool IsTerminal(this ServerMessage message) =>
        message is ScanCompletedMessage or CleanCompletedMessage or QuarantineSummaryMessage or StartupSetMessage
            or UninstallEntryMessage or PongMessage or ErrorMessage;
}
