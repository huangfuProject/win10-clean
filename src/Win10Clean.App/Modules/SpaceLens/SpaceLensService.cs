using System.Collections.Concurrent;
using System.IO.Enumeration;
using Microsoft.VisualBasic.FileIO;
using Win10Clean.Core.Formatting;

namespace Win10Clean.App.Modules.SpaceLens;

/// <summary>空间透镜里的一个节点：一个目录、一个文件，或者把小项合并起来的“其他”。</summary>
public sealed class SpaceNode
{
    public required string Path { get; init; }

    public required string Name { get; init; }

    public required long Bytes { get; init; }

    public bool IsDirectory { get; init; }

    public bool IsAggregate { get; init; }

    public long FileCount { get; init; }

    public IReadOnlyList<SpaceNode> Children { get; init; } = [];

    public string SizeText => ByteSize.Format(Bytes);

    public string FileCountText => FileCount > 0 ? $"{FileCount:N0} 个文件" : string.Empty;

    public bool CanDrillDown => Children.Count > 0;
}

public sealed record SpaceLensProgress(long DirectoriesScanned, long FilesScanned);

public interface ISpaceLensService
{
    /// <summary>统计一个目录下所有子目录和文件的大小，并整理成可以逐层查看的树。</summary>
    Task<SpaceNode> ScanAsync(string root, IProgress<SpaceLensProgress>? progress, CancellationToken ct);

    /// <summary>把一个文件或目录移入回收站。</summary>
    bool TrySendToRecycleBin(string path, bool isDirectory, out string? error);
}

public sealed class SpaceLensService : ISpaceLensService
{
    /// <summary>最多往下看这么多层，再深的层级合并到“其他”里。</summary>
    public const int MaxDepth = 4;

    private const int MaxDirectoriesPerLevel = 16;
    private const long MinimumBytesToKeep = 1024 * 1024;

    private static readonly EnumerationOptions FileOptions = new()
    {
        IgnoreInaccessible = true,
        // 空间统计必须包含隐藏和系统文件，所以不跳过任何属性，只由下面的代码排除重解析点。
        AttributesToSkip = FileAttributes.None,
    };

    private readonly record struct RawFile(string Path, string Name, long Bytes);

    // 每个目录只保留最大的几个文件，否则一百万个文件的路径会把内存吃光。
    private sealed class RawDirectory(string path)
    {
        private readonly List<RawFile> _files = [];

        public string Path { get; } = path;

        public long OwnBytes { get; private set; }

        public long OwnFileCount { get; private set; }

        public long TotalBytes { get; set; }

        public long TotalFileCount { get; set; }

        public List<RawDirectory> Directories { get; } = [];

        public IReadOnlyList<RawFile> Files => _files;

        public void AddFile(string name, long bytes)
        {
            OwnBytes += bytes;
            OwnFileCount++;
            if (_files.Count < 8)
            {
                _files.Add(new RawFile(System.IO.Path.Combine(Path, name), name, bytes));
                return;
            }

            var smallest = 0;
            for (var index = 1; index < _files.Count; index++)
            {
                if (_files[index].Bytes < _files[smallest].Bytes)
                {
                    smallest = index;
                }
            }

            if (bytes > _files[smallest].Bytes)
            {
                _files[smallest] = new RawFile(System.IO.Path.Combine(Path, name), name, bytes);
            }
        }

        public RawDirectory AddDirectory(string fullPath)
        {
            var child = new RawDirectory(fullPath);
            Directories.Add(child);
            return child;
        }
    }

    public async Task<SpaceNode> ScanAsync(string root, IProgress<SpaceLensProgress>? progress, CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(root);
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException(fullPath);
        }

        long directories = 0, files = 0;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var scannedRoot = new RawDirectory(fullPath);
        var queue = new ConcurrentQueue<RawDirectory>();
        queue.Enqueue(scannedRoot);

        // 固定数量的工作线程从队列里取目录来统计，比一层层递归并行更可控。
        var workers = Math.Clamp(Environment.ProcessorCount, 2, 12);
        var tasks = new Task[workers];
        for (var index = 0; index < workers; index++)
        {
            tasks[index] = Task.Run(() =>
            {
                while (queue.TryDequeue(out var directory))
                {
                    ct.ThrowIfCancellationRequested();
                    Populate(directory, queue);
                    Interlocked.Increment(ref directories);
                    Interlocked.Add(ref files, directory.OwnFileCount);

                    if (stopwatch.ElapsedMilliseconds >= 200)
                    {
                        stopwatch.Restart();
                        progress?.Report(new SpaceLensProgress(Interlocked.Read(ref directories), Interlocked.Read(ref files)));
                    }
                }
            }, ct);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        // 先把所有目录排成“父目录在子目录前面”的顺序，再倒着累加，每个目录就能得到自己的总大小。
        var ordered = new List<RawDirectory>();
        var pending = new Stack<RawDirectory>();
        pending.Push(scannedRoot);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            ordered.Add(current);
            foreach (var child in current.Directories)
            {
                pending.Push(child);
            }
        }

        for (var index = ordered.Count - 1; index >= 0; index--)
        {
            var directory = ordered[index];
            long total = directory.OwnBytes, count = directory.OwnFileCount;
            foreach (var child in directory.Directories)
            {
                total += child.TotalBytes;
                count += child.TotalFileCount;
            }

            directory.TotalBytes = total;
            directory.TotalFileCount = count;
        }

        return Build(scannedRoot, depth: 0);
    }

    public bool TrySendToRecycleBin(string path, bool isDirectory, out string? error)
    {
        try
        {
            if (isDirectory)
            {
                FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
            }
            else
            {
                FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
            }

            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        {
            error = "无法移入回收站，可能正在被使用或者没有权限。";
            return false;
        }
        catch (OperationCanceledException)
        {
            error = "已取消。";
            return false;
        }
    }

    private static void Populate(RawDirectory directory, ConcurrentQueue<RawDirectory> queue)
    {
        var info = new DirectoryInfo(directory.Path);
        try
        {
            foreach (var file in info.EnumerateFiles("*", FileOptions))
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                directory.AddFile(file.Name, file.Length);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        {
            // 这个目录读不了就按空目录处理。
        }

        try
        {
            foreach (var child in info.EnumerateDirectories("*", FileOptions))
            {
                // 目录联接和符号链接指向别处，跟进去会把同一批文件算两次。
                if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                queue.Enqueue(directory.AddDirectory(child.FullName));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        {
            // 同上。
        }
    }

    // 把完整的统计裁剪成适合查看的树：每层只保留最大的几个子目录和文件，剩下的合并成“其他”，所以每一层加起来正好等于父目录。
    private static SpaceNode Build(RawDirectory directory, int depth)
    {
        var children = new List<SpaceNode>();
        long shown = 0;

        if (depth < MaxDepth && directory.TotalBytes > 0)
        {
            var threshold = Math.Max(MinimumBytesToKeep, (long)(directory.TotalBytes * 0.004));

            foreach (var child in directory.Directories.OrderByDescending(item => item.TotalBytes).Take(MaxDirectoriesPerLevel))
            {
                if (child.TotalBytes < threshold)
                {
                    break;
                }

                children.Add(Build(child, depth + 1));
                shown += child.TotalBytes;
            }

            foreach (var file in directory.Files)
            {
                if (file.Bytes < threshold)
                {
                    continue;
                }

                children.Add(new SpaceNode
                {
                    Path = file.Path,
                    Name = file.Name,
                    Bytes = file.Bytes,
                    IsDirectory = false,
                    FileCount = 1,
                });
                shown += file.Bytes;
            }
        }

        var rest = directory.TotalBytes - shown;
        if (rest > 0)
        {
            children.Add(new SpaceNode
            {
                Path = directory.Path,
                Name = "其他较小的项目",
                Bytes = rest,
                IsAggregate = true,
            });
        }

        return new SpaceNode
        {
            Path = directory.Path,
            Name = directory.Path == Path.GetPathRoot(directory.Path)
                ? directory.Path.TrimEnd('\\')
                : Path.GetFileName(directory.Path),
            Bytes = directory.TotalBytes,
            IsDirectory = true,
            FileCount = directory.TotalFileCount,
            Children = children,
        };
    }
}
