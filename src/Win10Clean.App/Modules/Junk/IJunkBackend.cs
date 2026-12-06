using Win10Clean.App.Services;
using Win10Clean.Core.Cleaning;
using Win10Clean.Core.Rules;
using Win10Clean.Core.Scanning;
using Win10Clean.Protocol;
using Win10Clean.Scanner;

namespace Win10Clean.App.Modules.Junk;

/// <summary>扫描过程中的进度。</summary>
public sealed record ScanProgressInfo(long Files, long Bytes, string CategoryId);

/// <summary>
/// 系统垃圾的数据来源。优先走后台服务（有系统权限，能清理全机）；
/// 服务没装或没在运行时回退到本地引擎，只处理当前用户有权限的文件。
/// </summary>
public interface IJunkBackend
{
    bool UsesService { get; }

    Task<ScanCompletedMessage> ScanAsync(IProgress<ScanProgressInfo>? progress, CancellationToken ct);

    Task<CleanCompletedMessage> CleanAsync(IReadOnlyList<string> categoryIds, IProgress<ScanProgressInfo>? progress, CancellationToken ct);
}

public sealed class ServiceJunkBackend(ServiceClient client) : IJunkBackend
{
    public bool UsesService => true;

    public async Task<ScanCompletedMessage> ScanAsync(IProgress<ScanProgressInfo>? progress, CancellationToken ct)
    {
        await foreach (var message in client.SendAsync(RequestActions.Scan, null, ct).ConfigureAwait(false))
        {
            switch (message)
            {
                case ProgressMessage update:
                    progress?.Report(new ScanProgressInfo(update.FilesScanned, update.BytesScanned, update.CategoryId));
                    break;
                case ScanCompletedMessage completed:
                    return completed;
                case ErrorMessage error:
                    throw new ServerErrorException(error.Code, error.Message);
            }
        }

        throw new ServiceConnectionException("后台服务没有返回扫描结果。");
    }

    public async Task<CleanCompletedMessage> CleanAsync(IReadOnlyList<string> categoryIds, IProgress<ScanProgressInfo>? progress, CancellationToken ct)
    {
        await foreach (var message in client.SendAsync(RequestActions.Clean, categoryIds, ct).ConfigureAwait(false))
        {
            switch (message)
            {
                case ProgressMessage update:
                    progress?.Report(new ScanProgressInfo(update.FilesScanned, update.BytesScanned, update.CategoryId));
                    break;
                case CleanCompletedMessage completed:
                    return completed;
                case ErrorMessage error:
                    throw new ServerErrorException(error.Code, error.Message);
            }
        }

        throw new ServiceConnectionException("后台服务没有返回清理结果。");
    }
}

public sealed class LocalJunkBackend : IJunkBackend
{
    private readonly IRuleCatalog _catalog = new BuiltInRuleCatalog();
    private readonly ParallelJunkScanner _scanner = new();
    private readonly QuarantineCleaner _cleaner;

    public LocalJunkBackend()
    {
        var quarantine = new QuarantineStore(Path.Combine(AppRuntime.DataDirectory, "Quarantine"));
        _cleaner = new QuarantineCleaner(quarantine);
    }

    public bool UsesService => false;

    public async Task<ScanCompletedMessage> ScanAsync(IProgress<ScanProgressInfo>? progress, CancellationToken ct)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var report = await _scanner
            .ScanAsync(_catalog.All, ScanContext.ForCurrentProcess(), Adapt(progress), ct)
            .ConfigureAwait(false);

        return new ScanCompletedMessage
        {
            Categories = report.Categories.Select(ToReport).ToList(),
            TotalBytes = report.TotalBytes,
            TotalFiles = report.TotalFiles,
            ElapsedMilliseconds = stopwatch.ElapsedMilliseconds,
            IsElevated = AppRuntime.IsElevated,
        };
    }

    public Task<CleanCompletedMessage> CleanAsync(IReadOnlyList<string> categoryIds, IProgress<ScanProgressInfo>? progress, CancellationToken ct)
    {
        var rules = categoryIds
            .Select(id => _catalog.Find(id))
            .Where(rule => rule is not null)
            .Cast<JunkRule>()
            .ToList();

        return Task.Run(() =>
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var cleanProgress = progress is null
                ? null
                : new InlineProgress<CleanProgress>(update =>
                    progress.Report(new ScanProgressInfo(update.FilesCleaned, update.BytesCleaned, update.CategoryId)));
            var result = _cleaner.Clean(rules, ScanContext.ForCurrentProcess(), cleanProgress, ct);
            return new CleanCompletedMessage
            {
                Categories = result.Categories.Select(item => new Protocol.CategoryCleanReport
                {
                    CategoryId = item.CategoryId,
                    CleanedFiles = item.CleanedFiles,
                    CleanedBytes = item.CleanedBytes,
                    SkippedLocked = item.SkippedLocked,
                }).ToList(),
                CleanedFiles = result.CleanedFiles,
                CleanedBytes = result.CleanedBytes,
                SkippedLocked = result.SkippedLocked,
                QuarantineBatchId = result.QuarantineBatchId,
                ElapsedMilliseconds = stopwatch.ElapsedMilliseconds,
            };
        }, ct);
    }

    private static CategoryReport ToReport(CategoryScanResult result) => new()
    {
        CategoryId = result.Rule.CategoryId,
        Title = result.Rule.Title,
        Description = result.Rule.Description,
        IconGlyph = result.Rule.IconGlyph,
        Scope = result.Rule.Scope == JunkScope.Machine ? "machine" : "user",
        Roots = result.Roots,
        Bytes = result.Bytes,
        Files = result.Files,
    };

    private static IProgress<ScanProgress>? Adapt(IProgress<ScanProgressInfo>? progress) =>
        progress is null
            ? null
            : new InlineProgress<ScanProgress>(update => progress.Report(new ScanProgressInfo(update.FilesScanned, update.BytesScanned, update.CategoryId)));

    /// <summary>直接在扫描线程上回调。扫描器自己已经限流，这里不需要再排到界面线程。</summary>
    private sealed class InlineProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }
}
