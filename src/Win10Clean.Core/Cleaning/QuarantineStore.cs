using System.Text.Json;
using Win10Clean.Core.Scanning;

namespace Win10Clean.Core.Cleaning;

/// <summary>一个被移入隔离区的文件的记录，足够把它放回原位。</summary>
public sealed record QuarantineEntry(string OriginalPath, string StoredPath, long SizeBytes, string CategoryId, DateTime OriginalLastWriteUtc);

/// <summary>清单文件的内容。每批清理一份，和文件放在同一个目录里。</summary>
public sealed record QuarantineManifest(string BatchId, DateTime CreatedUtc, bool Completed, List<QuarantineEntry> Entries);

/// <summary>一次清理对应的隔离区目录。</summary>
public sealed class QuarantineBatch(string batchId, string directory, DateTime createdUtc)
{
    private readonly List<QuarantineEntry> _entries = [];

    public string BatchId { get; } = batchId;

    public string Directory { get; } = directory;

    public DateTime CreatedUtc { get; } = createdUtc;

    public IReadOnlyList<QuarantineEntry> Entries => _entries;

    internal void Add(QuarantineEntry entry) => _entries.Add(entry);
}

public sealed record PurgeResult(int BatchesRemoved, long BytesFreed);

public sealed record QuarantineSummary(int BatchCount, int EntryCount, long Bytes);

/// <summary>
/// 隔离区。清理不是直接删除，而是把文件移到这里并记录原始位置；
/// 过了保留期仍未被恢复的批次才真正删除。
/// </summary>
public sealed class QuarantineStore
{
    private const string ManifestFileName = "manifest.json";
    private const string BatchTimestampFormat = "yyyyMMdd-HHmmss";
    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _root;
    private readonly TimeProvider _time;

    public QuarantineStore(string rootDirectory, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _root = PathGuard.Normalize(rootDirectory);
        _time = timeProvider ?? TimeProvider.System;
        Directory.CreateDirectory(_root);
    }

    public string RootDirectory => _root;

    public QuarantineBatch CreateBatch()
    {
        var created = _time.GetUtcNow().UtcDateTime;
        var id = $"{created.ToString(BatchTimestampFormat, System.Globalization.CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}";
        var directory = Path.Combine(_root, id);
        Directory.CreateDirectory(directory);
        return new QuarantineBatch(id, directory, created);
    }

    /// <summary>把文件移入隔离区。文件被占用或没有权限时返回 null，由调用方计入“已跳过”。</summary>
    public QuarantineEntry? TryMoveToQuarantine(QuarantineBatch batch, JunkItem item, string sourceRoot)
    {
        try
        {
            var relative = Path.GetRelativePath(PathGuard.Normalize(sourceRoot), PathGuard.Normalize(item.Path));
            if (relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            {
                return null;
            }

            var destination = Path.Combine(batch.Directory, item.CategoryId, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (File.Exists(destination))
            {
                destination += "." + Guid.NewGuid().ToString("N");
            }

            File.Move(item.Path, destination);
            var entry = new QuarantineEntry(item.Path, destination, item.SizeBytes, item.CategoryId, item.LastWriteTimeUtc);
            batch.Add(entry);
            return entry;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>把当前批次写入清单。无论清理是正常结束还是中途取消都会调用。</summary>
    public void CompleteBatch(QuarantineBatch batch)
    {
        var manifest = new QuarantineManifest(batch.BatchId, batch.CreatedUtc, Completed: true, Entries: batch.Entries.ToList());
        try
        {
            var path = Path.Combine(batch.Directory, ManifestFileName);
            using var stream = File.Create(path);
            JsonSerializer.Serialize(stream, manifest, ManifestJson);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清单写不进去时文件本身已经在隔离区里；保留期到了会连同目录一起清掉。
        }
    }

    /// <summary>删除超过保留期的批次。</summary>
    public PurgeResult PurgeExpired(TimeSpan retention)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var removed = 0;
        long bytes = 0;
        foreach (var directory in EnumerateBatchDirectories())
        {
            var manifest = TryReadManifest(directory);
            if (manifest is null || manifest.CreatedUtc + retention > now)
            {
                continue;
            }

            try
            {
                DeleteTree(directory);
                removed++;
                bytes += manifest.Entries.Sum(entry => entry.SizeBytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 删除失败（多半是文件仍被占用）的批次留到下次再试。
            }
        }

        return new PurgeResult(removed, bytes);
    }

    public QuarantineSummary GetSummary()
    {
        var batches = 0;
        var entries = 0;
        long bytes = 0;
        foreach (var directory in EnumerateBatchDirectories())
        {
            var manifest = TryReadManifest(directory);
            if (manifest is null)
            {
                continue;
            }

            batches++;
            entries += manifest.Entries.Count;
            bytes += manifest.Entries.Sum(entry => entry.SizeBytes);
        }

        return new QuarantineSummary(batches, entries, bytes);
    }

    // 只列出隔离区根目录的直接子目录，并且不跟随重解析点。
    private IEnumerable<string> EnumerateBatchDirectories()
    {
        if (!Directory.Exists(_root))
        {
            yield break;
        }

        foreach (var directory in Directory.EnumerateDirectories(_root))
        {
            string full;
            try
            {
                full = PathGuard.Normalize(directory);
                if (!PathGuard.IsWithinRoot(_root, full))
                {
                    continue;
                }

                if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                continue;
            }

            yield return full;
        }
    }

    private static QuarantineManifest? TryReadManifest(string directory)
    {
        try
        {
            var path = Path.Combine(directory, ManifestFileName);
            if (!File.Exists(path))
            {
                return null;
            }

            var manifest = JsonSerializer.Deserialize<QuarantineManifest>(File.ReadAllBytes(path), ManifestJson);
            return manifest is null || manifest.BatchId != Path.GetFileName(directory) ? null : manifest;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // 逐个文件删除：先去掉只读属性，遇到重解析点只删除链接本身，不进入它指向的位置。
    private static void DeleteTree(string directory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    Directory.Delete(entry, recursive: false);
                }
                else
                {
                    File.Delete(entry);
                }

                continue;
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                DeleteTree(entry);
                continue;
            }

            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(entry, attributes & ~FileAttributes.ReadOnly);
            }

            File.Delete(entry);
        }

        Directory.Delete(directory, recursive: false);
    }
}
