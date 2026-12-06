using Win10Clean.Core.Rules;
using Win10Clean.Core.Scanning;

namespace Win10Clean.Core.Cleaning;

public sealed record CleanProgress(string CategoryId, long FilesCleaned, long BytesCleaned);

public sealed record CategoryCleanReport(string CategoryId, long CleanedFiles, long CleanedBytes, long SkippedLocked);

/// <summary>一次清理的结果。被占用而跳过的文件单独计数，不算失败。</summary>
public sealed record CleanReport(IReadOnlyList<CategoryCleanReport> Categories, long CleanedFiles, long CleanedBytes, long SkippedLocked, string QuarantineBatchId);

public interface ICleaner
{
    /// <summary>
    /// 清理给定的类别。实现必须在清理前重新扫描：预览之后文件可能已被修改，
    /// 只有此刻仍满足规则的文件才会被处理。
    /// </summary>
    CleanReport Clean(IReadOnlyList<JunkRule> rules, ScanContext context, IProgress<CleanProgress>? progress, CancellationToken ct);
}

public sealed class QuarantineCleaner(QuarantineStore quarantine, TimeProvider? timeProvider = null) : ICleaner
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public CleanReport Clean(IReadOnlyList<JunkRule> rules, ScanContext context, IProgress<CleanProgress>? progress, CancellationToken ct)
    {
        var utcNow = _time.GetUtcNow().UtcDateTime;
        var batch = quarantine.CreateBatch();
        var reports = new List<CategoryCleanReport>(rules.Count);
        long totalFiles = 0, totalBytes = 0, totalSkipped = 0;

        try
        {
            foreach (var rule in rules)
            {
                ct.ThrowIfCancellationRequested();
                long files = 0, bytes = 0, skipped = 0;

                foreach (var target in rule.Resolve(context))
                {
                    if (ProtectedPaths.IsProtectedRoot(target.Root, context))
                    {
                        continue;
                    }

                    foreach (var item in JunkFileEnumerator.EnumerateEligible(target, utcNow, ct))
                    {
                        var entry = quarantine.TryMoveToQuarantine(batch, item, target.Root);
                        if (entry is null)
                        {
                            skipped++;
                            continue;
                        }

                        files++;
                        bytes += entry.SizeBytes;
                        progress?.Report(new CleanProgress(rule.CategoryId, files, bytes));
                    }
                }

                reports.Add(new CategoryCleanReport(rule.CategoryId, files, bytes, skipped));
                totalFiles += files;
                totalBytes += bytes;
                totalSkipped += skipped;
            }
        }
        finally
        {
            quarantine.CompleteBatch(batch);
        }

        return new CleanReport(reports, totalFiles, totalBytes, totalSkipped, batch.BatchId);
    }
}
