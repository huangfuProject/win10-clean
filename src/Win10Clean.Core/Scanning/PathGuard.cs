using System.IO.Enumeration;
using Win10Clean.Core.Rules;

namespace Win10Clean.Core.Scanning;

/// <summary>
/// 路径安全守卫。每一道检查都对应一类真实事故：越界删除、跟着目录联接走进系统目录、删掉正在使用的文件。
/// 任何“能不能删”的判断都必须经过这里，不要在调用方另写一份。
/// </summary>
public static class PathGuard
{
    private static readonly DateTime OldestPlausibleTimestamp = new(1980, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>转成不带结尾分隔符的绝对路径（盘符根目录除外）。</summary>
    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || !string.Equals(root, full, StringComparison.OrdinalIgnoreCase))
        {
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return full;
    }

    /// <summary>candidate 是否严格位于 root 之内（不等于 root 本身）。前缀相同但名字不同的兄弟目录不算。</summary>
    public static bool IsWithinRoot(string root, string candidate)
    {
        var rootPath = Normalize(root);
        var candidatePath = Normalize(candidate);
        if (candidatePath.Length <= rootPath.Length)
        {
            return false;
        }

        var rootWithSeparator = rootPath.EndsWith(Path.DirectorySeparatorChar)
            ? rootPath
            : rootPath + Path.DirectorySeparatorChar;

        return candidatePath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>判断一个文件当前是否可以清理。任何一步出错都按“不可清理”处理。</summary>
    public static bool IsEligible(string root, string candidate, JunkRule rule, DateTime utcNow)
    {
        string full;
        FileAttributes attributes;
        DateTime lastWrite;
        DateTime created;
        try
        {
            full = Normalize(candidate);
            if (!IsWithinRoot(root, full))
            {
                return false;
            }

            // 目录和重解析点（目录联接、符号链接）一律不碰：跟随联接可能走出根目录，进入系统区域。
            attributes = File.GetAttributes(full);
            if ((attributes & FileAttributes.Directory) != 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            if ((attributes & FileAttributes.System) != 0)
            {
                return false;
            }

            var name = Path.GetFileName(full);
            foreach (var pattern in rule.Exclusions)
            {
                if (Wildcard.IsMatch(pattern, name))
                {
                    return false;
                }
            }

            lastWrite = File.GetLastWriteTimeUtc(full);
            created = File.GetCreationTimeUtc(full);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }

        // 读不到时间时 Windows 会返回 1601 年，不能把这种文件当成“很旧”而放行。
        if (lastWrite < OldestPlausibleTimestamp || created < OldestPlausibleTimestamp)
        {
            return false;
        }

        // 创建时间和修改时间取较晚的那个，避免删掉刚释放出来的旧文件。
        var newest = lastWrite > created ? lastWrite : created;
        return newest <= utcNow - rule.MinAge;
    }
}

/// <summary>任何清理目标的根目录都不能等于、也不能包含这些系统关键目录。</summary>
public static class ProtectedPaths
{
    public static IReadOnlyList<string> GetProtectedRoots(ScanContext context)
    {
        var roots = new List<string>();
        Add(context.UserProfilePath);
        Add(context.WindowsDirectory);
        Add(context.ProgramDataDirectory);
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.System));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86));
        return roots;

        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                roots.Add(PathGuard.Normalize(path));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // 路径在这台机器上不合法时不加入保护名单；它本身也不会被规则解析出来。
            }
        }
    }

    /// <summary>
    /// 根目录是盘符根、等于某个关键目录，或者是某个关键目录的上级时都视为受保护。
    /// </summary>
    public static bool IsProtectedRoot(string root, ScanContext context)
    {
        string full;
        try
        {
            full = PathGuard.Normalize(root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }

        var volumeRoot = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(volumeRoot) || string.Equals(volumeRoot, full, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var protectedRoot in GetProtectedRoots(context))
        {
            if (string.Equals(protectedRoot, full, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // root 是关键目录的上级，例如 C:\Windows 或 C:\Users\xxx。
            var rootWithSeparator = full + Path.DirectorySeparatorChar;
            if (protectedRoot.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
