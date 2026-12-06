using Win10Clean.Core.Rules;

namespace Win10Clean.Core.Scanning;

/// <summary>
/// 解析规则路径时使用的上下文。<see cref="UserProfilePath"/> 必须是“发起请求的用户”的目录，
/// 后台服务以 SYSTEM 运行，直接读环境变量会得到错误的结果。
/// </summary>
public sealed record ScanContext(string? UserProfilePath, string WindowsDirectory, string ProgramDataDirectory)
{
    public const string UserProfileToken = "%USERPROFILE%";
    public const string WindowsToken = "%WINDIR%";
    public const string ProgramDataToken = "%PROGRAMDATA%";

    public static ScanContext ForCurrentProcess() => new(
        UserProfilePath: Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        WindowsDirectory: Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        ProgramDataDirectory: Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));

    /// <summary>展开占位符。缺少必要的目录时返回 null，调用方应跳过该目标并给出提示。</summary>
    public string? Expand(string template)
    {
        var result = template;
        foreach (var (token, value) in Tokens())
        {
            if (!result.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            result = result.Replace(token, value, StringComparison.OrdinalIgnoreCase);
        }

        return result;

        IEnumerable<(string Token, string? Value)> Tokens()
        {
            yield return (UserProfileToken, UserProfilePath);
            yield return (WindowsToken, WindowsDirectory);
            yield return (ProgramDataToken, ProgramDataDirectory);
        }
    }
}

/// <summary>一个符合清理条件的文件。</summary>
public sealed record JunkItem(string Path, long SizeBytes, DateTime LastWriteTimeUtc, string CategoryId);

/// <summary>规则中的一个目标解析后的真实目录。</summary>
public readonly record struct ResolvedTarget(JunkRule Rule, JunkTarget Target, string Root);

/// <summary>单个类别的扫描结果。</summary>
public sealed record CategoryScanResult(JunkRule Rule, IReadOnlyList<string> Roots, long Bytes, long Files, string? Warning);

/// <summary>一次扫描的完整结果。</summary>
public sealed record ScanReport(IReadOnlyList<CategoryScanResult> Categories)
{
    public long TotalBytes => Categories.Sum(c => c.Bytes);

    public long TotalFiles => Categories.Sum(c => c.Files);
}

public static class RuleExtensions
{
    /// <summary>把规则里的路径模板展开成真实目录。</summary>
    public static IReadOnlyList<ResolvedTarget> Resolve(this JunkRule rule, ScanContext context)
    {
        var resolved = new List<ResolvedTarget>(rule.Targets.Count);
        foreach (var target in rule.Targets)
        {
            var expanded = context.Expand(target.PathTemplate);
            if (string.IsNullOrWhiteSpace(expanded))
            {
                continue;
            }

            resolved.Add(new ResolvedTarget(rule, target, PathGuard.Normalize(expanded)));
        }

        return resolved;
    }
}
