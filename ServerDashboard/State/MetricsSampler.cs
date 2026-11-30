using ServerDashboard.Logging;
using ServerDashboard.Metrics;
using ServerDashboard.State;

namespace ServerDashboard.State;

/// <summary>后台采样服务：每 2 秒采集一次，30 秒写入一次历史文件。</summary>
public sealed class MetricsSampler : BackgroundService
{
    public const double SampleIntervalSeconds = 2.0;
    private static readonly TimeSpan PersistInterval = TimeSpan.FromSeconds(30);

    private readonly MetricsProvider oMetrics;
    private readonly GpuCollector oGpuCollector;
    private readonly DashboardState oState;
    private readonly HistoryStore oHistoryStore;
    private readonly AppLogger oLogger;

    public MetricsSampler(
        MetricsProvider oMetrics,
        GpuCollector oGpuCollector,
        DashboardState oState,
        HistoryStore oHistoryStore,
        AppLogger oLogger)
    {
        this.oMetrics = oMetrics;
        this.oGpuCollector = oGpuCollector;
        this.oState = oState;
        this.oHistoryStore = oHistoryStore;
        this.oLogger = oLogger;
    }

    protected override async Task ExecuteAsync(CancellationToken oStoppingToken)
    {
        oLogger.Info("指标采样服务已启动（采样间隔 2 秒，历史写入间隔 30 秒）");

        try
        {
            List<MetricSample> lstHistory = oHistoryStore.LoadRecentSamples(240);
            if (lstHistory.Count > 0)
            {
                oState.LoadSamples(lstHistory);
                oLogger.Info($"已载入 {lstHistory.Count} 条历史采样点用于预填图表");
            }
        }
        catch (Exception oException)
        {
            oLogger.Warn($"载入历史采样点失败：{oException.Message}");
        }

        long lPreviousReceived = 0;
        long lPreviousSent = 0;
        DateTimeOffset tsPrevious = DateTimeOffset.UtcNow;
        DateTimeOffset tsLastPersist = DateTimeOffset.MinValue;
        bool bFirstSample = true;

        while (!oStoppingToken.IsCancellationRequested)
        {
            DateTimeOffset tsTickStart = DateTimeOffset.UtcNow;
            try
            {
                double dCpuUsage = oMetrics.ReadCpuUsage();
                double? dCpuTemperature = oMetrics.ReadCpuTemperature();
                MemoryReading oMemory = oMetrics.ReadMemory();
                IReadOnlyList<GpuReading> lstGpus = oGpuCollector.GetGpus();
                (long lReceived, long lSent) oTotals = oMetrics.ReadNetworkTotals();

                DateTimeOffset tsNow = DateTimeOffset.UtcNow;
                double dSeconds = Math.Max(0.001d, (tsNow - tsPrevious).TotalSeconds);
                double dRxRate = 0;
                double dTxRate = 0;

                if (!bFirstSample)
                {
                    if (oTotals.lReceived >= lPreviousReceived)
                    {
                        dRxRate = (oTotals.lReceived - lPreviousReceived) / dSeconds;
                    }

                    if (oTotals.lSent >= lPreviousSent)
                    {
                        dTxRate = (oTotals.lSent - lPreviousSent) / dSeconds;
                    }
                }

                lPreviousReceived = oTotals.lReceived;
                lPreviousSent = oTotals.lSent;
                tsPrevious = tsNow;
                bFirstSample = false;

                MetricSample oSample = new()
                {
                    Timestamp = tsNow,
                    CpuUsagePercent = Math.Clamp(dCpuUsage, 0, 100),
                    CpuTemperatureC = dCpuTemperature,
                    Memory = oMemory,
                    Gpus = lstGpus.ToList(),
                    ReceivedBytesPerSecond = Math.Max(0, dRxRate),
                    SentBytesPerSecond = Math.Max(0, dTxRate)
                };

                oState.AddSample(oSample);

                if (tsLastPersist == DateTimeOffset.MinValue || tsNow - tsLastPersist >= PersistInterval)
                {
                    oHistoryStore.Append(oSample);
                    tsLastPersist = tsNow;
                }
            }
            catch (Exception oException)
            {
                oLogger.Error("指标采样失败", oException);
            }

            TimeSpan tsElapsed = DateTimeOffset.UtcNow - tsTickStart;
            TimeSpan tsDelay = TimeSpan.FromSeconds(SampleIntervalSeconds) - tsElapsed;
            if (tsDelay < TimeSpan.FromMilliseconds(200))
            {
                tsDelay = TimeSpan.FromMilliseconds(200);
            }

            try
            {
                await Task.Delay(tsDelay, oStoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        MetricSample? oLastSample = oState.GetLatestSample();
        if (oLastSample != null)
        {
            oHistoryStore.Append(oLastSample);
        }

        oLogger.Info("指标采样服务已停止");
    }
}

/// <summary>每周清理一次过旧的历史与日志（启动时也会执行一次）。</summary>
public sealed class RetentionService : BackgroundService
{
    private readonly HistoryStore oHistoryStore;
    private readonly AppLogger oLogger;

    public RetentionService(HistoryStore oHistoryStore, AppLogger oLogger)
    {
        this.oHistoryStore = oHistoryStore;
        this.oLogger = oLogger;
    }

    protected override async Task ExecuteAsync(CancellationToken oStoppingToken)
    {
        try
        {
            oHistoryStore.CleanupOldRecords(30, 30);
        }
        catch (Exception oException)
        {
            oLogger.Warn($"启动清理过期记录失败：{oException.Message}");
        }

        using PeriodicTimer oTimer = new(TimeSpan.FromDays(7));
        try
        {
            while (await oTimer.WaitForNextTickAsync(oStoppingToken).ConfigureAwait(false))
            {
                oHistoryStore.CleanupOldRecords(30, 30);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止。
        }
    }
}
