using Win10Clean.Core.Formatting;
using Win10Clean.Core.Scanning;

namespace Win10Clean.Tests;

public sealed class PathGuardTests : IDisposable
{
    private readonly Sandbox _sandbox = Sandbox.Create();

    public void Dispose() => _sandbox.Dispose();

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(-5, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1 KB")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(1024L * 1024 * 3, "3 MB")]
    [InlineData(1024L * 1024 * 1024 * 1024, "1 TB")]
    public void ByteSize_formats_in_readable_units(long bytes, string expected) =>
        Assert.Equal(expected, ByteSize.Format(bytes));

    [Fact]
    public void Normalize_removes_trailing_separator_except_for_drive_root()
    {
        Assert.Equal(@"C:\", PathGuard.Normalize(@"C:\"));
        Assert.Equal(@"C:\Windows", PathGuard.Normalize(@"C:\Windows\"));
        Assert.Equal(@"C:\Windows", PathGuard.Normalize(@"C:\a\..\Windows"));
    }

    [Fact]
    public void IsWithinRoot_rejects_root_itself_and_siblings_with_shared_prefix()
    {
        var root = _sandbox.Dir("root");
        Assert.False(PathGuard.IsWithinRoot(root, root));
        Assert.True(PathGuard.IsWithinRoot(root, Path.Combine(root, "a.txt")));
        Assert.True(PathGuard.IsWithinRoot(root, Path.Combine(root, "sub", "deeper", "a.txt")));
        Assert.False(PathGuard.IsWithinRoot(root, root + "2\\a.txt"));
        Assert.False(PathGuard.IsWithinRoot(root, Path.Combine(_sandbox.Root, "..", "elsewhere.txt")));
    }

    [Fact]
    public void IsWithinRoot_ignores_case()
    {
        var root = _sandbox.Dir("Root");
        var candidate = Path.Combine(root.ToUpperInvariant(), "a.txt");
        Assert.True(PathGuard.IsWithinRoot(root, candidate));
    }

    [Fact]
    public void IsEligible_accepts_old_file_inside_root()
    {
        var root = _sandbox.Dir("root");
        var file = _sandbox.OldFile(Path.Combine("root", "a.txt"));
        Assert.True(PathGuard.IsEligible(root, file, Rules.Temp(), DateTime.UtcNow));
    }

    [Fact]
    public void IsEligible_rejects_file_outside_root()
    {
        var root = _sandbox.Dir("root");
        var outside = _sandbox.OldFile("outside.txt");
        Assert.False(PathGuard.IsEligible(root, outside, Rules.Temp(), DateTime.UtcNow));
    }

    [Fact]
    public void IsEligible_rejects_recent_file_even_when_rule_wants_any_age()
    {
        var root = _sandbox.Dir("root");
        var file = _sandbox.WriteFile(Path.Combine("root", "fresh.txt"));
        Assert.False(PathGuard.IsEligible(root, file, Rules.Temp(), DateTime.UtcNow));
    }

    [Fact]
    public void IsEligible_uses_the_later_of_write_and_creation_time()
    {
        var root = _sandbox.Dir("root");
        var file = _sandbox.OldFile(Path.Combine("root", "recent-copy.txt"));

        // 把旧文件复制过来时，修改时间保留、创建时间是现在：它其实刚出现在这里，不能当成旧文件。
        File.SetCreationTimeUtc(file, DateTime.UtcNow);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-30));

        Assert.False(PathGuard.IsEligible(root, file, Rules.Temp(minAge: TimeSpan.FromDays(7)), DateTime.UtcNow));
    }

    [Fact]
    public void IsEligible_rejects_system_attribute()
    {
        var root = _sandbox.Dir("root");
        var file = _sandbox.OldFile(Path.Combine("root", "system.txt"));
        File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.System);
        Assert.False(PathGuard.IsEligible(root, file, Rules.Temp(), DateTime.UtcNow));
    }

    [Fact]
    public void IsEligible_rejects_directories()
    {
        var root = _sandbox.Dir("root");
        var sub = _sandbox.Dir(Path.Combine("root", "sub"));
        Assert.False(PathGuard.IsEligible(root, sub, Rules.Temp(), DateTime.UtcNow));
    }

    [Fact]
    public void IsEligible_rejects_excluded_patterns_case_insensitively()
    {
        var root = _sandbox.Dir("root");
        var file = _sandbox.OldFile(Path.Combine("root", "Keep.TXT"));
        var rule = Rules.Temp(excluded: ["keep.*"]);
        Assert.False(PathGuard.IsEligible(root, file, rule, DateTime.UtcNow));
        Assert.True(PathGuard.IsEligible(root, file, Rules.Temp(), DateTime.UtcNow));
    }

    [Fact]
    public void IsEligible_rejects_implausible_timestamps()
    {
        var root = _sandbox.Dir("root");
        var file = _sandbox.WriteFile(Path.Combine("root", "ancient.txt"));

        // 读不到时间时系统会返回 1601 年；这种文件不能因为“很旧”而被放行。
        File.SetLastWriteTimeUtc(file, new DateTime(1601, 1, 3, 0, 0, 0, DateTimeKind.Utc));
        File.SetCreationTimeUtc(file, new DateTime(1601, 1, 3, 0, 0, 0, DateTimeKind.Utc));

        Assert.False(PathGuard.IsEligible(root, file, Rules.Temp(), DateTime.UtcNow));
    }

    [Fact]
    public void IsEligible_returns_false_for_missing_file()
    {
        var root = _sandbox.Dir("root");
        var missing = Path.Combine(root, "does-not-exist.txt");
        Assert.False(PathGuard.IsEligible(root, missing, Rules.Temp(), DateTime.UtcNow));
    }

    [Fact]
    public void ProtectedPaths_rejects_drive_root_and_critical_directories()
    {
        var context = new ScanContext(@"C:\Users\somewhere", @"C:\Windows", @"C:\ProgramData");

        Assert.True(ProtectedPaths.IsProtectedRoot(@"C:\", context));
        Assert.True(ProtectedPaths.IsProtectedRoot(@"C:\Windows", context));

        // 关键目录的下级不等于关键目录本身，是否可清理由规则决定，这里不做判断。
        Assert.False(ProtectedPaths.IsProtectedRoot(@"C:\Windows\System32\config", context));

        // 某个关键目录的上级也不能当清理根目录。
        Assert.True(ProtectedPaths.IsProtectedRoot(@"C:\Windows\System32", context));
        Assert.True(ProtectedPaths.IsProtectedRoot(@"C:\Users", context));

        Assert.False(ProtectedPaths.IsProtectedRoot(@"C:\Users\somewhere\AppData\Local\Temp", context));
        Assert.False(ProtectedPaths.IsProtectedRoot(@"D:\Data\cache", context));
    }

    [Fact]
    public void ProtectedPaths_treats_invalid_path_as_protected()
    {
        Assert.True(ProtectedPaths.IsProtectedRoot("", Sandbox.DetachedContext));
        Assert.True(ProtectedPaths.IsProtectedRoot("   ", Sandbox.DetachedContext));
    }
}

public sealed class WildcardTests
{
    [Theory]
    [InlineData("*.tmp", "a.tmp", true)]
    [InlineData("*.tmp", "A.TMP", true)]
    [InlineData("*.tmp", "a.tmp.bak", false)]
    [InlineData("*", "anything", true)]
    [InlineData("a?c", "abc", true)]
    [InlineData("a?c", "ac", false)]
    [InlineData("a?c", "abbc", false)]
    [InlineData("file.txt", "file.txt", true)]
    [InlineData("file.txt", "file.txt.bak", false)]
    [InlineData("*.log", "dir\\x.log", true)]
    [InlineData("a\\b", "a\\b", false)]
    [InlineData("", "x", false)]
    public void IsMatch_behaves_like_windows_file_patterns(string pattern, string name, bool expected) =>
        Assert.Equal(expected, Wildcard.IsMatch(pattern, name));
}
