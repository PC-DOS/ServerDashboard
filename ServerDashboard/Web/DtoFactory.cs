using ServerDashboard.Configuration;
using ServerDashboard.Metrics;
using ServerDashboard.State;

namespace ServerDashboard.Web;

/// <summary>将内部状态转换为 Web API DTO。</summary>
public static class DtoFactory
{
    public static OverviewDto BuildOverview(
        DashboardState oState,
        ConfigSnapshot oConfigSnapshot,
        HostInfo oHost,
        MetricsProvider oMetrics,
        IconProvider oIcons,
        int iPort,
        int iReloadIntervalSeconds,
        bool bAdminMode)
    {
        List<MetricSample> lstSamples = oState.GetSamples();
        MetricSample oLatest = oLatestSample(lstSamples);
        CpuStaticInfo oCpuInfo = oMetrics.CpuInfo;

        OverviewDto oDto = new()
        {
            ServerTime = DateTimeOffset.Now,
            AdminMode = bAdminMode,
            SampleIntervalSeconds = MetricsSampler.SampleIntervalSeconds,
            Config = new ConfigSummaryDto
            {
                Title = oConfigSnapshot.Config.Title,
                IconUrl = oIcons.GetIconUrl(oConfigSnapshot.Config.Icon),
                FavIconUrl = oIcons.GetIconUrl(oConfigSnapshot.Config.FavIcon),
                Notification = oConfigSnapshot.Config.Notification,
                TrafficControl = oConfigSnapshot.Config.TrafficControl,
                FileUploadSizeLimitGB = oConfigSnapshot.Config.FileUploadSizeLimitGB,
                Port = iPort,
                ReloadedAt = oConfigSnapshot.LoadedAt,
                Version = oConfigSnapshot.Version,
                ReloadIntervalSeconds = iReloadIntervalSeconds
            },
            Host = new HostDto
            {
                HostName = oHost.HostName,
                OsName = oHost.OsName,
                Kernel = oHost.Kernel,
                Architecture = MetricsProvider.GetFriendlyArchitecture(oHost.Architecture),
                UptimeSeconds = Math.Max(0, oMetrics.GetUptimeSeconds()),
                IsElevated = oHost.IsElevated,
                StartedAt = oHost.StartedAt,
                ProcessId = Environment.ProcessId
            },
            Cpu = new CpuDto
            {
                UsagePercent = oLatest.CpuUsagePercent,
                TemperatureC = oLatest.CpuTemperatureC,
                Model = oCpuInfo.Model,
                PhysicalCores = oCpuInfo.PhysicalCores,
                LogicalCores = oCpuInfo.LogicalCores,
                BaseFrequencyMHz = oCpuInfo.BaseFrequencyMHz,
                BaseFrequencyText = MetricsProvider.FormatFrequency(oCpuInfo.BaseFrequencyMHz)
            },
            Memory = new MemoryDto
            {
                TotalBytes = oLatest.Memory.TotalBytes,
                UsedBytes = oLatest.Memory.UsedBytes,
                AvailableBytes = oLatest.Memory.AvailableBytes,
                SwapTotalBytes = oLatest.Memory.SwapTotalBytes,
                SwapUsedBytes = oLatest.Memory.SwapUsedBytes,
                UsagePercent = oLatest.Memory.UsagePercent
            },
            Network = new NetworkDto
            {
                RxBytesPerSec = oLatest.ReceivedBytesPerSecond,
                TxBytesPerSec = oLatest.SentBytesPerSecond
            }
        };

        foreach (MetricSample oSample in lstSamples)
        {
            long lTimestamp = oSample.Timestamp.ToUnixTimeMilliseconds();
            oDto.Cpu.History.Add(new ChartPointDto { T = lTimestamp, V = Math.Round(oSample.CpuUsagePercent, 2) });
            if (oSample.CpuTemperatureC is double dCpuTemperature)
            {
                oDto.Cpu.TemperatureHistory.Add(new ChartPointDto { T = lTimestamp, V = Math.Round(dCpuTemperature, 2) });
            }

            oDto.Memory.History.Add(new ChartPointDto { T = lTimestamp, V = Math.Round(oSample.Memory.UsagePercent, 2) });
            oDto.Network.History.Add(new NetworkPointDto
            {
                T = lTimestamp,
                Rx = Math.Round(oSample.ReceivedBytesPerSecond, 2),
                Tx = Math.Round(oSample.SentBytesPerSecond, 2)
            });
        }

        foreach (GpuReading oGpu in oLatest.Gpus)
        {
            GpuDto oGpuDto = new()
            {
                Id = oGpu.Id,
                Name = oGpu.Name,
                Vendor = oGpu.Vendor,
                DriverVersion = oGpu.DriverVersion,
                BusId = oGpu.BusId,
                TotalVramBytes = oGpu.TotalVramBytes,
                UsedVramBytes = oGpu.UsedVramBytes,
                UtilizationPercent = oGpu.UtilizationPercent,
                VramUsagePercent = oGpu.VramUsagePercent,
                TemperatureC = oGpu.TemperatureC
            };

            foreach (MetricSample oSample in lstSamples)
            {
                long lTimestamp = oSample.Timestamp.ToUnixTimeMilliseconds();
                GpuReading? oHistoryGpu = oSample.Gpus.FirstOrDefault(o => string.Equals(o.Id, oGpu.Id, StringComparison.Ordinal));
                if (oHistoryGpu == null)
                {
                    continue;
                }

                if (oHistoryGpu.UtilizationPercent is double dUsage)
                {
                    oGpuDto.UsageHistory.Add(new ChartPointDto { T = lTimestamp, V = Math.Round(dUsage, 2) });
                }

                if (oHistoryGpu.VramUsagePercent is double dVramUsage)
                {
                    oGpuDto.VramHistory.Add(new ChartPointDto { T = lTimestamp, V = Math.Round(dVramUsage, 2) });
                }

                if (oHistoryGpu.TemperatureC is double dGpuTemperature)
                {
                    oGpuDto.TemperatureHistory.Add(new ChartPointDto { T = lTimestamp, V = Math.Round(dGpuTemperature, 2) });
                }
            }

            oDto.Gpus.Add(oGpuDto);
        }

        return oDto;
    }

    public static HistoryDto BuildHistory(
        string sRange,
        List<MetricSample> lstSamples,
        DateTimeOffset tsFrom,
        DateTimeOffset tsTo,
        int iResolutionSeconds,
        IReadOnlyList<GpuReading> lstCurrentGpus)
    {
        HistoryDto oDto = new()
        {
            Range = sRange,
            From = tsFrom,
            To = tsTo,
            ResolutionSeconds = iResolutionSeconds
        };

        foreach (MetricSample oSample in lstSamples)
        {
            long lTimestamp = oSample.Timestamp.ToUnixTimeMilliseconds();
            oDto.Cpu.Add(new ChartPointDto { T = lTimestamp, V = Math.Round(oSample.CpuUsagePercent, 2) });
            oDto.Memory.Add(new ChartPointDto { T = lTimestamp, V = Math.Round(oSample.Memory.UsagePercent, 2) });
            oDto.Network.Add(new NetworkPointDto
            {
                T = lTimestamp,
                Rx = Math.Round(oSample.ReceivedBytesPerSecond, 2),
                Tx = Math.Round(oSample.SentBytesPerSecond, 2)
            });

            if (oSample.CpuTemperatureC is double dCpuTemperature)
            {
                oDto.CpuTemperature.Add(new ChartPointDto { T = lTimestamp, V = Math.Round(dCpuTemperature, 2) });
            }
        }

        foreach (GpuReading oGpu in lstCurrentGpus)
        {
            GpuHistoryDto oGpuHistory = new()
            {
                Id = oGpu.Id,
                Name = oGpu.Name
            };

            foreach (MetricSample oSample in lstSamples)
            {
                GpuReading? oHistoryGpu = oSample.Gpus.FirstOrDefault(o => string.Equals(o.Id, oGpu.Id, StringComparison.Ordinal));
                if (oHistoryGpu == null)
                {
                    continue;
                }

                long lTimestamp = oSample.Timestamp.ToUnixTimeMilliseconds();
                if (oHistoryGpu.UtilizationPercent is double dUsage)
                {
                    oGpuHistory.Usage.Add(new ChartPointDto { T = lTimestamp, V = Math.Round(dUsage, 2) });
                }

                if (oHistoryGpu.VramUsagePercent is double dVramUsage)
                {
                    oGpuHistory.Vram.Add(new ChartPointDto { T = lTimestamp, V = Math.Round(dVramUsage, 2) });
                }

                if (oHistoryGpu.TemperatureC is double dTemperature)
                {
                    oGpuHistory.Temperature.Add(new ChartPointDto { T = lTimestamp, V = Math.Round(dTemperature, 2) });
                }
            }

            oDto.Gpus.Add(oGpuHistory);
        }

        return oDto;
    }

    private static MetricSample oLatestSample(List<MetricSample> lstSamples)
    {
        return lstSamples.Count > 0
            ? lstSamples[^1]
            : new MetricSample { Timestamp = DateTimeOffset.Now };
    }

    public static ToolsDto BuildTools(ConfigSnapshot oConfigSnapshot, IconProvider oIcons, bool bAdminMode)
    {
        ToolsDto oDto = new()
        {
            ReloadedAt = oConfigSnapshot.LoadedAt,
            Version = oConfigSnapshot.Version
        };

        for (int i = 0; i < oConfigSnapshot.Config.MaintenanceTools.Count; i++)
        {
            MaintenanceToolConfig oTool = oConfigSnapshot.Config.MaintenanceTools[i];
            if (oTool.IsAdminOnly && !bAdminMode)
            {
                continue;
            }

            oDto.Tools.Add(new ToolDto
            {
                Index = i,
                Name = oTool.Name,
                IconUrl = oIcons.GetIconUrl(oTool.Icon),
                PromptType = oTool.ResultPromptType,
                IsAdminOnly = oTool.IsAdminOnly,
                Widgets = oTool.Widgets.Select(oWidget => new WidgetDto
                {
                    Type = oWidget.Type,
                    Text = oWidget.Text,
                    ResultVar = oWidget.ResultVar
                }).ToList()
            });
        }

        return oDto;
    }
}
