using System.Diagnostics;
using Win10Clean.Core.Rules;
using Win10Clean.Core.Scanning;

namespace Win10Clean.Tests;

/// <summary>
/// 每个测试一个独立的临时目录，路径里带随机 ID，保证互不影响；用完整个目录删掉。
/// 这个目录只属于测试自己，里面的任何东西都可以随意创建和删除。
/// </summary>
internal sealed class Sandbox : IDisposable
{
    private readonly string _root;

    private Sandbox(string root)
    {
        _root = root;
    }

    public static Sandbox Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "Win10Clean.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return new Sandbox(root);
    }

    /// <summary>一个与真实目录无关的上下文：用户目录和 ProgramData 指向不存在的位置，避免测试碰到真实文件。</summary>
    public static ScanContext DetachedContext { get; } = new(
        UserProfilePath: @"Z:\Win10Clean.Tests\no-profile",
        WindowsDirectory: @"Z:\Win10Clean.Tests\windows",
        ProgramDataDirectory: @"Z:\Win10Clean.Tests\programdata");

    public string Root => _root;

    public string Dir(string relative)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(path);
        return path;
    }

    public string WriteFile(string relative, int bytes = 10, FileAttributes? attributes = null)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        if (attributes is { } extra)
        {
            File.SetAttributes(path, File.GetAttributes(path) | extra);
        }

        return path;
    }

    /// <summary>写入一个“很旧”的文件：创建时间和修改时间都在许多天以前，满足任何最小文件年龄。</summary>
    public string OldFile(string relative, int bytes = 10, int daysOld = 30)
    {
        var path = WriteFile(relative, bytes);
        var stamp = DateTime.UtcNow.AddDays(-daysOld);
        File.SetLastWriteTimeUtc(path, stamp);
        File.SetCreationTimeUtc(path, stamp);
        return path;
    }

    /// <summary>创建一个目录联接（不需要管理员权限）。失败时返回 null，测试据此跳过。</summary>
    public string? TryCreateJunction(string linkPath, string targetPath)
    {
        var start = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        using var process = Process.Start(start);
        process?.WaitForExit();
        return process is { ExitCode: 0 } && Directory.Exists(linkPath) ? linkPath : null;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                foreach (var entry in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(entry, FileAttributes.Normal);
                }

                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 个别文件被占用时留给系统临时目录清理，不影响测试结果。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>手动推进的时间，用来测试保留期。</summary>
internal sealed class MutableClock(DateTimeOffset? start = null) : TimeProvider
{
    private DateTimeOffset _now = start ?? DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now = _now.Add(by);
}

internal static class Rules
{
    public const string Category = "testTemp";

    public static JunkRule Temp(string pattern = "*", bool recursive = true, TimeSpan? minAge = null, string[]? excluded = null) => new(
        CategoryId: Category,
        Title: "测试临时文件",
        Description: "仅用于测试",
        IconGlyph: "\uE74D",
        Scope: JunkScope.User,
        Targets: [new JunkTarget("%USERPROFILE%\\Temp", pattern, recursive)],
        MinAge: minAge ?? TimeSpan.FromDays(1),
        ExcludedFilePatterns: excluded);
}
