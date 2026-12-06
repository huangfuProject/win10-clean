using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Win10Clean.Core.Scanning;
using Win10Clean.Core.Cleaning;
using Win10Clean.Core.Errors;
using Win10Clean.Core.Rules;
using Win10Clean.Scanner;
using Win10Clean.Protocol;
using Win10Clean.Service.Ipc;

namespace Win10Clean.Service;

/// <summary>把一个请求分发到对应的业务逻辑。这里是授权判断的唯一入口。</summary>
internal sealed class RequestDispatcher(
    IRuleCatalog catalog,
    IJunkScanner scanner,
    ICleaner cleaner,
    QuarantineStore quarantine,
    StartupApprovedStore startup,
    UninstallRegistryStore uninstallRegistry,
    IOptions<ServiceOptions> options,
    TimeProvider timeProvider,
    ILogger<RequestDispatcher> logger)
{
    public async Task DispatchAsync(ClientRequest request, ClientIdentity client, PipeMessageSink sink, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        logger.LogInformation("Handling {Action}.", request.Action);

        switch (request.Action)
        {
            case RequestActions.Ping:
                sink.Write(new PongMessage
                {
                    RequestId = request.RequestId,
                    ServiceVersion = typeof(RequestDispatcher).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
                    ElapsedMilliseconds = stopwatch.ElapsedMilliseconds,
                });
                break;

            case RequestActions.Scan:
                await ScanAsync(request, client, sink, ct).ConfigureAwait(false);
                break;

            case RequestActions.Clean:
                await CleanAsync(request, client, sink, ct).ConfigureAwait(false);
                break;

            case RequestActions.Quarantine:
            {
                var summary = quarantine.GetSummary();
                sink.Write(new QuarantineSummaryMessage
                {
                    RequestId = request.RequestId,
                    BatchCount = summary.BatchCount,
                    EntryCount = summary.EntryCount,
                    Bytes = summary.Bytes,
                    RetentionDays = options.Value.QuarantineRetentionDays,
                });
                break;
            }

            case RequestActions.StartupSet:
            {
                var change = request.Startup ?? throw new InvalidRequestException("请求里缺少登录项信息。");
                var result = startup.Set(change);
                if (!result.Applied)
                {
                    logger.LogWarning("Startup change rejected: {Reason}", result.Message);
                }

                sink.Write(new StartupSetMessage
                {
                    RequestId = request.RequestId,
                    Scope = change.Scope,
                    Kind = change.Kind,
                    Name = change.Name,
                    Enabled = change.Enabled,
                    Applied = result.Applied,
                    Message = result.Message,
                });
                break;
            }

            case RequestActions.RemoveUninstallEntry:
            {
                var reference = request.UninstallEntry ?? throw new InvalidRequestException("请求里缺少卸载登记信息。");
                var removal = uninstallRegistry.Remove(reference);
                sink.Write(new UninstallEntryMessage
                {
                    RequestId = request.RequestId,
                    Removed = removal.Removed,
                    Message = removal.Message,
                });
                break;
            }

            default:
                throw new CleanException(ErrorCodes.UnknownAction, $"不支持的操作：{request.Action}。");
        }

        logger.LogInformation("Completed {Action} in {ElapsedMs}ms.", request.Action, stopwatch.ElapsedMilliseconds);
    }

    private async Task ScanAsync(ClientRequest request, ClientIdentity client, PipeMessageSink sink, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var progress = new ThrottledProgress<ScanProgress>(
            timeProvider,
            TimeSpan.FromMilliseconds(options.Value.ProgressIntervalMs),
            sink,
            update => sink.Write(new ProgressMessage
            {
                RequestId = request.RequestId,
                Stage = RequestActions.Scan,
                CategoryId = update.CategoryId,
                FilesScanned = update.FilesScanned,
                BytesScanned = update.BytesScanned,
            }));

        var report = await scanner
            .ScanAsync(catalog.All, CreateScanContext(client), progress, ct)
            .ConfigureAwait(false);

        sink.Write(new ScanCompletedMessage
        {
            RequestId = request.RequestId,
            Categories = report.Categories.Select(result => new CategoryReport
            {
                CategoryId = result.Rule.CategoryId,
                Title = result.Rule.Title,
                Description = result.Rule.Description,
                IconGlyph = result.Rule.IconGlyph,
                Scope = result.Rule.Scope == JunkScope.Machine ? "machine" : "user",
                Roots = result.Roots,
                Bytes = result.Bytes,
                Files = result.Files,
                Warning = WarningText.Localize(result.Warning),
            }).ToList(),
            TotalBytes = report.TotalBytes,
            TotalFiles = report.TotalFiles,
            ElapsedMilliseconds = stopwatch.ElapsedMilliseconds,
            IsElevated = client.IsElevatedAdministrator,
        });
    }

    private async Task CleanAsync(ClientRequest request, ClientIdentity client, PipeMessageSink sink, CancellationToken ct)
    {
        var rules = ResolveRules(request.CategoryIds);

        // 授权检查放在任何清理动作之前：只要含有一个系统级类别且调用方未提权，整个请求都不执行。
        if (rules.Any(rule => rule.Scope == JunkScope.Machine) && !client.IsElevatedAdministrator)
        {
            throw new ElevationRequiredException();
        }

        var stopwatch = Stopwatch.StartNew();
        var progress = new ThrottledProgress<CleanProgress>(
            timeProvider,
            TimeSpan.FromMilliseconds(options.Value.ProgressIntervalMs),
            sink,
            update => sink.Write(new ProgressMessage
            {
                RequestId = request.RequestId,
                Stage = RequestActions.Clean,
                CategoryId = update.CategoryId,
                FilesScanned = update.FilesCleaned,
                BytesScanned = update.BytesCleaned,
            }));

        var context = CreateScanContext(client);
        var result = await Task.Run(() => cleaner.Clean(rules, context, progress, ct), ct).ConfigureAwait(false);

        logger.LogInformation(
            "Cleaned {Files} files ({Bytes} bytes), skipped {Skipped} in use, batch {BatchId}.",
            result.CleanedFiles,
            result.CleanedBytes,
            result.SkippedLocked,
            result.QuarantineBatchId);

        sink.Write(new CleanCompletedMessage
        {
            RequestId = request.RequestId,
            Categories = result.Categories.Select(report => new Protocol.CategoryCleanReport
            {
                CategoryId = report.CategoryId,
                CleanedFiles = report.CleanedFiles,
                CleanedBytes = report.CleanedBytes,
                SkippedLocked = report.SkippedLocked,
            }).ToList(),
            CleanedFiles = result.CleanedFiles,
            CleanedBytes = result.CleanedBytes,
            SkippedLocked = result.SkippedLocked,
            QuarantineBatchId = result.QuarantineBatchId,
            ElapsedMilliseconds = stopwatch.ElapsedMilliseconds,
        });
    }

    // 只接受已知的类别 ID。请求里出现别的任何内容都直接拒绝。
    private IReadOnlyList<JunkRule> ResolveRules(string[]? categoryIds)
    {
        if (categoryIds is null || categoryIds.Length == 0)
        {
            throw new InvalidRequestException("请至少选择一个清理类别。");
        }

        var rules = new List<JunkRule>(categoryIds.Length);
        foreach (var categoryId in categoryIds.Distinct(StringComparer.Ordinal))
        {
            if (catalog.Find(categoryId) is not { } rule)
            {
                throw new UnknownCategoryException(categoryId);
            }

            rules.Add(rule);
        }

        return rules;
    }

    private static ScanContext CreateScanContext(ClientIdentity client) => new(
        UserProfilePath: ClientIdentityResolver.TryGetUserProfilePath(client.UserSid),
        WindowsDirectory: Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        ProgramDataDirectory: Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
}

internal static class WarningText
{
    /// <summary>把扫描器给出的原因码翻译成给用户看的说明。</summary>
    public static string? Localize(string? code) => code switch
    {
        "access_denied" => "部分目录没有权限读取，可能需要更高的权限。",
        "protected_root" => "目标目录受系统保护，已跳过。",
        "profile_unavailable" => "无法定位用户目录，已跳过。",
        "reparse_root" => "目标是一个目录联接，已跳过。",
        "io_error" => "读取目标目录时出错，已跳过。",
        _ => code,
    };
}
