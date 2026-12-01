using ServerDashboard.Logging;

namespace ServerDashboard.Disks;

/// <summary>每小时为各已挂载卷根目录排队一次异步占用扫描；实际并发由 DiskUsageService 限制。</summary>
public sealed class DiskUsageWarmupService : BackgroundService
{
    private readonly DiskService oDiskService;
    private readonly DiskUsageService oUsageService;
    private readonly AppLogger oLogger;

    public DiskUsageWarmupService(DiskService oDiskService, DiskUsageService oUsageService, AppLogger oLogger)
    {
        this.oDiskService = oDiskService;
        this.oUsageService = oUsageService;
        this.oLogger = oLogger;
    }

    protected override async Task ExecuteAsync(CancellationToken oStoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(5), oStoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!oStoppingToken.IsCancellationRequested)
        {
            try
            {
                DiskSnapshot oSnapshot = await oDiskService.GetSnapshotAsync(false, oStoppingToken).ConfigureAwait(false);
                foreach (MountedVolume oVolume in oSnapshot.Volumes.Take(16))
                {
                    if (oStoppingToken.IsCancellationRequested)
                    {
                        break;
                    }

                    await oUsageService.EnsureScanAsync(oVolume.MountPoint).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception oException)
            {
                oLogger.Warn($"目录占用定时扫描排队失败：{oException.Message}");
            }

            try
            {
                await Task.Delay(TimeSpan.FromHours(1), oStoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
