using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Win10Clean.Core.Cleaning;

namespace Win10Clean.Service;

/// <summary>定期删除过了保留期的隔离区批次，真正释放磁盘空间。</summary>
internal sealed class QuarantineMaintenanceService(
    QuarantineStore quarantine,
    IOptions<ServiceOptions> options,
    TimeProvider timeProvider,
    ILogger<QuarantineMaintenanceService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var retention = TimeSpan.FromDays(options.Value.QuarantineRetentionDays);

        // 启动后等半分钟再执行第一次，不和服务启动抢磁盘。
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false);
            PurgeExpired(retention);

            using var timer = new PeriodicTimer(TimeSpan.FromHours(6), timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                PurgeExpired(retention);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // 正在停止服务。
        }
    }

    private void PurgeExpired(TimeSpan retention)
    {
        try
        {
            var result = quarantine.PurgeExpired(retention);
            if (result.BatchesRemoved > 0)
            {
                logger.LogInformation(
                    "Purged {Batches} expired quarantine batches, freed {Bytes} bytes.",
                    result.BatchesRemoved,
                    result.BytesFreed);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Purging expired quarantine batches failed.");
        }
    }
}
