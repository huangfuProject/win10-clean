using Win10Clean.Core.Rules;

namespace Win10Clean.Core.Scanning;

/// <summary>
/// 文件枚举器。扫描与清理共用同一套“是否可清理”的判定，保证预览看到的和实际清理的完全一致。
/// </summary>
public static class JunkFileEnumerator
{
    private static readonly EnumerationOptions DeepOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        MatchCasing = MatchCasing.CaseInsensitive,
        MatchType = MatchType.Simple,
    };

    private static readonly EnumerationOptions ShallowOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        MatchCasing = MatchCasing.CaseInsensitive,
        MatchType = MatchType.Simple,
    };

    /// <summary>
    /// 列出目标目录下符合清理条件的文件。遇到无权访问的文件直接跳过，不让一次读取失败中断整次扫描。
    /// </summary>
    public static IEnumerable<JunkItem> EnumerateEligible(ResolvedTarget target, DateTime utcNow, CancellationToken ct = default)
    {
        if (!Directory.Exists(target.Root))
        {
            yield break;
        }

        var options = target.Target.Recursive ? DeepOptions : ShallowOptions;
        foreach (var file in Directory.EnumerateFiles(target.Root, target.Target.FilePattern, options))
        {
            ct.ThrowIfCancellationRequested();
            if (!PathGuard.IsEligible(target.Root, file, target.Rule, utcNow))
            {
                continue;
            }

            long length;
            DateTime lastWrite;
            try
            {
                var info = new FileInfo(file);
                length = info.Length;
                lastWrite = info.LastWriteTimeUtc;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            yield return new JunkItem(file, length, lastWrite, target.Rule.CategoryId);
        }
    }
}
