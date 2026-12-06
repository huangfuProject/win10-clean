using System.IO.Enumeration;
using Microsoft.VisualBasic.FileIO;

namespace Win10Clean.App.Modules.LargeFiles;

public sealed record LargeFileInfo(string Path, string Name, string Folder, long Bytes, DateTime LastWriteUtc);

public sealed record LargeFileScanProgress(long FilesScanned, long BytesScanned, string? CurrentRoot);

public interface ILargeFileService
{
    /// <summary>在用户的常用文件夹里查找大而旧的文件。</summary>
    Task<IReadOnlyList<LargeFileInfo>> ScanAsync(IProgress<LargeFileScanProgress>? progress, CancellationToken ct);

    /// <summary>把一个文件移入回收站。</summary>
    bool TrySendToRecycleBin(string path, out string? error);
}

public sealed class LargeFileService : ILargeFileService
{
    /// <summary>“大而旧”：超过 100 MB 且 180 天没有修改过。</summary>
    public const long LargeThresholdBytes = 100L * 1024 * 1024;

    /// <summary>“特别大”：超过 1 GB，不管多久前修改的。</summary>
    public const long HugeThresholdBytes = 1L * 1024 * 1024 * 1024;

    public const int MaxResults = 500;

    private static readonly TimeSpan OldAge = TimeSpan.FromDays(180);

    private static readonly EnumerationOptions Options = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
        MatchCasing = MatchCasing.CaseInsensitive,
    };

    private static readonly string[] KnownFolders =
    [
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
    ];

    public IReadOnlyList<string> Roots { get; } = KnownFolders
        .Where(Directory.Exists)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    public async Task<IReadOnlyList<LargeFileInfo>> ScanAsync(IProgress<LargeFileScanProgress>? progress, CancellationToken ct)
    {
        var found = new System.Collections.Concurrent.ConcurrentBag<LargeFileInfo>();
        var utcNow = DateTime.UtcNow;
        long files = 0, bytes = 0;

        var parallelOptions = new ParallelOptions
        {
            CancellationToken = ct,
            MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 4),
        };

        await Parallel.ForEachAsync(Roots, parallelOptions, (root, token) =>
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var lastReport = 0L;
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", Options))
                {
                    if (!IsCandidate(file, utcNow))
                    {
                        continue;
                    }

                    var info = new FileInfo(file);
                    var entry = new LargeFileInfo(file, info.Name, Path.GetDirectoryName(file) ?? root, info.Length, info.LastWriteTimeUtc);
                    found.Add(entry);
                    Interlocked.Add(ref files, 1);
                    Interlocked.Add(ref bytes, entry.Bytes);

                    var elapsed = stopwatch.ElapsedMilliseconds;
                    if (elapsed - lastReport >= 300)
                    {
                        lastReport = elapsed;
                        progress?.Report(new LargeFileScanProgress(
                            Interlocked.Read(ref files),
                            Interlocked.Read(ref bytes),
                            root));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 这个文件夹读不下去就跳过，不影响其它文件夹。
            }

            token.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        return found.OrderByDescending(entry => entry.Bytes).Take(MaxResults).ToList();
    }

    public bool TrySendToRecycleBin(string path, out string? error)
    {
        try
        {
            // 超过回收站容量上限的文件会被系统直接删除，调用方必须提前告知用户。
            FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        {
            error = "无法移入回收站，文件可能正在被使用。";
            return false;
        }
        catch (OperationCanceledException)
        {
            error = "已取消。";
            return false;
        }
    }

    // 读不到大小或时间的文件不算候选，避免把刚创建的文件当成“旧文件”。
    private static bool IsCandidate(string file, DateTime utcNow)
    {
        try
        {
            var info = new FileInfo(file);
            if (info.Length >= HugeThresholdBytes)
            {
                return true;
            }

            return info.Length >= LargeThresholdBytes && info.LastWriteTimeUtc <= utcNow - OldAge;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
