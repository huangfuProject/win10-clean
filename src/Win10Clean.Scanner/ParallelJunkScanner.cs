using System.Collections.Concurrent;
using System.Diagnostics;
using Win10Clean.Core.Rules;
using Win10Clean.Core.Scanning;

namespace Win10Clean.Scanner;

public sealed record ScanProgress(string CategoryId, long FilesScanned, long BytesScanned, string? CurrentRoot);

public interface IJunkScanner
{
    /// <summary>并行扫描多个目录。进度回调会被限流，调用方不需要自己去节流。</summary>
    Task<ScanReport> ScanAsync(IReadOnlyList<JunkRule> rules, ScanContext context, IProgress<ScanProgress>? progress, CancellationToken ct);
}

/// <summary>并行度有上限的目录扫描器：同时最多扫描 8 个目录，避免把磁盘队列占满影响用户正在做的事。</summary>
public sealed class ParallelJunkScanner : IJunkScanner
{
    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(250);

    private readonly TimeProvider _time;
    private readonly int _maxParallelism;

    public ParallelJunkScanner(int maxParallelism = 0, TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _maxParallelism = maxParallelism > 0 ? Math.Min(maxParallelism, 16) : Math.Min(Environment.ProcessorCount, 8);
    }

    private readonly record struct RootScanResult(ResolvedTarget Target, long Files, long Bytes, string? Warning);

    public async Task<ScanReport> ScanAsync(IReadOnlyList<JunkRule> rules, ScanContext context, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var utcNow = _time.GetUtcNow().UtcDateTime;
        var targets = new List<ResolvedTarget>();
        var skipped = new List<(JunkRule Rule, string Warning)>();

        foreach (var rule in rules)
        {
            var resolved = rule.Resolve(context);
            var needsProfile = rule.Targets.Any(target => target.PathTemplate.Contains(ScanContext.UserProfileToken, StringComparison.OrdinalIgnoreCase));
            if (resolved.Count == 0 && needsProfile && string.IsNullOrWhiteSpace(context.UserProfilePath))
            {
                skipped.Add((rule, "profile_unavailable"));
            }

            foreach (var target in resolved)
            {
                if (ProtectedPaths.IsProtectedRoot(target.Root, context))
                {
                    skipped.Add((rule, "protected_root"));
                }
                else
                {
                    targets.Add(target);
                }
            }
        }

        long totalFiles = 0, totalBytes = 0;
        var results = new ConcurrentBag<RootScanResult>();
        var parallelOptions = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = _maxParallelism };

        await Parallel.ForEachAsync(
            targets,
            parallelOptions,
            (target, token) =>
            {
                var stopwatch = Stopwatch.StartNew();
                var lastReport = 0L;
                long files = 0, bytes = 0;

                var result = ScanRoot(
                    target,
                    utcNow,
                    (localFiles, localBytes) =>
                    {
                        files = localFiles;
                        bytes = localBytes;

                        // 每个目录最多每 250ms 上报一次，避免小文件很多时进度回调比扫描本身还慢。
                        var elapsed = stopwatch.ElapsedMilliseconds;
                        if (elapsed - lastReport < ReportInterval.TotalMilliseconds)
                        {
                            return;
                        }

                        lastReport = elapsed;
                        progress?.Report(new ScanProgress(
                            target.Rule.CategoryId,
                            Interlocked.Read(ref totalFiles) + files,
                            Interlocked.Read(ref totalBytes) + bytes,
                            target.Root));
                    },
                    token);

                Interlocked.Add(ref totalFiles, result.Files);
                Interlocked.Add(ref totalBytes, result.Bytes);
                results.Add(result);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        var categories = rules.Select(rule =>
        {
            var parts = results.Where(result => string.Equals(result.Target.Rule.CategoryId, rule.CategoryId, StringComparison.Ordinal)).ToList();
            var warnings = parts
                .Select(part => part.Warning)
                .Concat(skipped.Where(item => item.Rule == rule).Select(item => item.Warning))
                .Where(warning => warning is not null)
                .Select(warning => warning!)
                .Distinct()
                .ToList();

            return new CategoryScanResult(
                rule,
                parts.Select(part => part.Target.Root).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                parts.Sum(part => part.Bytes),
                parts.Sum(part => part.Files),
                warnings.FirstOrDefault());
        }).ToList();

        return new ScanReport(categories);
    }

    private static RootScanResult ScanRoot(
        ResolvedTarget target,
        DateTime utcNow,
        Action<long, long> reporter,
        CancellationToken ct)
    {
        try
        {
            // Directory.Exists 在没有权限时也返回 false，所以直接尝试读取一次来区分“不存在”和“无权访问”。
            var attributes = File.GetAttributes(target.Root);
            if ((attributes & FileAttributes.Directory) == 0)
            {
                return new RootScanResult(target, 0, 0, null);
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                return new RootScanResult(target, 0, 0, "reparse_root");
            }

            var probe = Directory.EnumerateFileSystemEntries(target.Root).GetEnumerator();
            try
            {
                probe.MoveNext();
            }
            catch (UnauthorizedAccessException)
            {
                return new RootScanResult(target, 0, 0, "access_denied");
            }
            catch (IOException)
            {
                return new RootScanResult(target, 0, 0, "io_error");
            }
            finally
            {
                probe.Dispose();
            }
        }
        catch (DirectoryNotFoundException)
        {
            return new RootScanResult(target, 0, 0, null);
        }
        catch (FileNotFoundException)
        {
            return new RootScanResult(target, 0, 0, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new RootScanResult(target, 0, 0, "access_denied");
        }

        long files = 0, bytes = 0;
        try
        {
            foreach (var item in JunkFileEnumerator.EnumerateEligible(target, utcNow, ct))
            {
                files++;
                bytes += item.SizeBytes;
                reporter(files, bytes);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new RootScanResult(target, files, bytes, "access_denied");
        }

        return new RootScanResult(target, files, bytes, null);
    }
}
