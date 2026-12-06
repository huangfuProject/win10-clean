using System.ComponentModel.DataAnnotations;

namespace Win10Clean.Service;

/// <summary>
/// 服务配置。全部来自 appsettings.json 和环境变量（例如 Win10Clean__PipeName），
/// 启动时集中校验，不合法就直接失败，不带病运行。
/// 这里没有任何密钥：服务只在本机通过管道通信，不需要凭据。
/// </summary>
public sealed class ServiceOptions
{
    public const string SectionName = "Win10Clean";
    public const string DefaultPipeName = "Win10Clean.Service";

    [Required]
    [RegularExpression(@"^[A-Za-z0-9._-]{1,80}$", ErrorMessage = "管道名只能包含字母、数字、点、下划线和连字符。")]
    public string PipeName { get; set; } = DefaultPipeName;

    /// <summary>隔离区目录。留空时使用 %ProgramData%\Win10Clean\Quarantine。</summary>
    public string? QuarantineDirectory { get; set; }

    [Range(1, 365)]
    public int QuarantineRetentionDays { get; set; } = 14;

    [Range(1, 32)]
    public int MaxParallelism { get; set; } = 8;

    [Range(100, 5000)]
    public int ProgressIntervalMs { get; set; } = 300;

    public string ResolveQuarantineDirectory()
    {
        if (string.IsNullOrWhiteSpace(QuarantineDirectory))
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Win10Clean",
                "Quarantine");
        }

        return Environment.ExpandEnvironmentVariables(QuarantineDirectory);
    }
}
