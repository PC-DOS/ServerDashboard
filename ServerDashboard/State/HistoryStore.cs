using System.Text.Json;
using ServerDashboard.Logging;
using ServerDashboard.Metrics;
using ServerDashboard.Web;

namespace ServerDashboard.State;

/// <summary>内存中的一个采样点。</summary>
public sealed class MetricSample
{
    public DateTimeOffset Timestamp { get; set; }
    public double CpuUsagePercent { get; set; }
    public double? CpuTemperatureC { get; set; }
    public MemoryReading Memory { get; set; } = new();
    public List<GpuReading> Gpus { get; set; } = new();
    public double ReceivedBytesPerSecond { get; set; }
    public double SentBytesPerSecond { get; set; }
}

/// <summary>写入 Data/History 的采样点。</summary>
public sealed class PersistedSample
{
    public DateTimeOffset Timestamp { get; set; }
    public double CpuUsagePercent { get; set; }
    public double? CpuTemperatureC { get; set; }
    public double MemoryUsagePercent { get; set; }
    public double ReceivedBytesPerSecond { get; set; }
    public double SentBytesPerSecond { get; set; }
    public List<PersistedGpuSample> Gpus { get; set; } = new();
}

public sealed class PersistedGpuSample
{
    public string Id { get; set; } = string.Empty;
    public double? UtilizationPercent { get; set; }
    public double? VramUsagePercent { get; set; }
    public double? TemperatureC { get; set; }
}

public sealed class PersistedHistoryFile
{
    public List<PersistedSample> Samples { get; set; } = new();
}

/// <summary>JSON 历史记录与日志保留策略。</summary>
public sealed class HistoryStore
{
    private const int MaxSamplesPerFile = 5000;

    private readonly object oLock = new();
    private readonly AppLogger oLogger;
    private readonly string sHistoryDirectory;
    private string sCurrentDate = string.Empty;
    private List<PersistedSample> lstCurrentFileSamples = new();

    public HistoryStore(string sHistoryDirectory, AppLogger oLogger)
    {
        this.sHistoryDirectory = sHistoryDirectory;
        this.oLogger = oLogger;
        Directory.CreateDirectory(sHistoryDirectory);
    }

    /// <summary>追加一条采样记录；默认每 30 秒调用一次。</summary>
    public void Append(MetricSample oSample)
    {
        PersistedSample oPersisted = new()
        {
            Timestamp = oSample.Timestamp,
            CpuUsagePercent = Math.Round(oSample.CpuUsagePercent, 2),
            CpuTemperatureC = oSample.CpuTemperatureC is double dCpuTemperature ? Math.Round(dCpuTemperature, 2) : null,
            MemoryUsagePercent = Math.Round(oSample.Memory.UsagePercent, 2),
            ReceivedBytesPerSecond = Math.Round(oSample.ReceivedBytesPerSecond, 2),
            SentBytesPerSecond = Math.Round(oSample.SentBytesPerSecond, 2),
            Gpus = oSample.Gpus.Select(oGpu => new PersistedGpuSample
            {
                Id = oGpu.Id,
                UtilizationPercent = oGpu.UtilizationPercent,
                VramUsagePercent = oGpu.VramUsagePercent,
                TemperatureC = oGpu.TemperatureC
            }).ToList()
        };

        lock (oLock)
        {
            try
            {
                string sDate = oSample.Timestamp.ToLocalTime().ToString("yyyy-MM-dd");
                if (!string.Equals(sCurrentDate, sDate, StringComparison.Ordinal))
                {
                    sCurrentDate = sDate;
                    lstCurrentFileSamples = LoadSamples(GetFilePath(sDate));
                }

                lstCurrentFileSamples.Add(oPersisted);
                if (lstCurrentFileSamples.Count > MaxSamplesPerFile)
                {
                    lstCurrentFileSamples.RemoveRange(0, lstCurrentFileSamples.Count - MaxSamplesPerFile);
                }

                SaveSamples(GetFilePath(sDate), lstCurrentFileSamples);
            }
            catch (Exception oException)
            {
                oLogger.Error("写入历史数据失败", oException);
            }
        }
    }

    /// <summary>读取最近若干条历史记录，用于启动时预填图表。</summary>
    public List<MetricSample> LoadRecentSamples(int iMaxCount)
    {
        List<PersistedSample> lstAll = new();
        lock (oLock)
        {
            try
            {
                DateTimeOffset tsNow = DateTimeOffset.Now;
                for (int iDayOffset = 0; iDayOffset <= 1; iDayOffset++)
                {
                    string sDate = tsNow.AddDays(-iDayOffset).ToString("yyyy-MM-dd");
                    string sPath = GetFilePath(sDate);
                    if (File.Exists(sPath))
                    {
                        lstAll.AddRange(LoadSamples(sPath));
                    }
                }
            }
            catch (Exception oException)
            {
                oLogger.Warn($"读取历史数据失败：{oException.Message}");
            }
        }

        return lstAll
            .OrderBy(o => o.Timestamp)
            .TakeLast(Math.Max(1, iMaxCount))
            .Select(ToMetricSample)
            .ToList();
    }

    /// <summary>
    /// 读取指定时间范围的历史记录，并在数据量过大时按时间桶取平均值。
    /// 返回的 ResolutionSeconds 表示聚合后的时间分辨率。
    /// </summary>
    public (List<MetricSample> Samples, int ResolutionSeconds) QueryRange(
        DateTimeOffset tsFrom,
        DateTimeOffset tsTo,
        int iMaxPoints)
    {
        List<MetricSample> lstRaw = new();
        lock (oLock)
        {
            try
            {
                DateTime tsStartDate = tsFrom.ToLocalTime().Date;
                DateTime tsEndDate = tsTo.ToLocalTime().Date;
                for (DateTime tsDate = tsStartDate; tsDate <= tsEndDate; tsDate = tsDate.AddDays(1))
                {
                    string sPath = GetFilePath(tsDate.ToString("yyyy-MM-dd"));
                    if (!File.Exists(sPath))
                    {
                        continue;
                    }

                    foreach (PersistedSample oSample in LoadSamples(sPath))
                    {
                        if (oSample.Timestamp >= tsFrom && oSample.Timestamp <= tsTo)
                        {
                            lstRaw.Add(ToMetricSample(oSample));
                        }
                    }
                }
            }
            catch (Exception oException)
            {
                oLogger.Warn($"查询历史范围失败：{oException.Message}");
            }
        }

        lstRaw.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        int iMax = Math.Max(10, iMaxPoints);
        if (lstRaw.Count <= iMax)
        {
            return (lstRaw, 30);
        }

        double dTotalMilliseconds = Math.Max(1000, (tsTo - tsFrom).TotalMilliseconds);
        long lBucketMilliseconds = Math.Max(1000L, (long)(dTotalMilliseconds / iMax));
        Dictionary<long, SampleAccumulator> dictBuckets = new();
        foreach (MetricSample oSample in lstRaw)
        {
            long lBucket = (long)((oSample.Timestamp - tsFrom).TotalMilliseconds / lBucketMilliseconds);
            lBucket = Math.Clamp(lBucket, 0, iMax - 1);
            if (!dictBuckets.TryGetValue(lBucket, out SampleAccumulator? oAccumulator))
            {
                oAccumulator = new SampleAccumulator
                {
                    Timestamp = tsFrom.AddMilliseconds(lBucket * lBucketMilliseconds + lBucketMilliseconds / 2.0)
                };
                dictBuckets[lBucket] = oAccumulator;
            }

            oAccumulator.Add(oSample);
        }

        List<MetricSample> lstAggregated = dictBuckets
            .OrderBy(o => o.Key)
            .Select(o => o.Value.ToSample())
            .ToList();

        return (lstAggregated, (int)Math.Max(1L, lBucketMilliseconds / 1000L));
    }

    private static MetricSample ToMetricSample(PersistedSample oSample)
    {
        return new MetricSample
        {
            Timestamp = oSample.Timestamp,
            CpuUsagePercent = oSample.CpuUsagePercent,
            CpuTemperatureC = oSample.CpuTemperatureC,
            Memory = new MemoryReading { UsagePercent = oSample.MemoryUsagePercent },
            ReceivedBytesPerSecond = oSample.ReceivedBytesPerSecond,
            SentBytesPerSecond = oSample.SentBytesPerSecond,
            Gpus = oSample.Gpus.Select(oGpu => new GpuReading
            {
                Id = oGpu.Id,
                UtilizationPercent = oGpu.UtilizationPercent,
                VramUsagePercent = oGpu.VramUsagePercent,
                TemperatureC = oGpu.TemperatureC
            }).ToList()
        };
    }

    private sealed class GpuAccumulator
    {
        public double UsageSum;
        public int UsageCount;
        public double VramSum;
        public int VramCount;
        public double TemperatureSum;
        public int TemperatureCount;

        public void Add(GpuReading oGpu)
        {
            if (oGpu.UtilizationPercent is double dUsage)
            {
                UsageSum += dUsage;
                UsageCount++;
            }

            if (oGpu.VramUsagePercent is double dVram)
            {
                VramSum += dVram;
                VramCount++;
            }

            if (oGpu.TemperatureC is double dTemperature)
            {
                TemperatureSum += dTemperature;
                TemperatureCount++;
            }
        }

        public GpuReading ToReading(string sId)
        {
            return new GpuReading
            {
                Id = sId,
                UtilizationPercent = UsageCount > 0 ? UsageSum / UsageCount : null,
                VramUsagePercent = VramCount > 0 ? VramSum / VramCount : null,
                TemperatureC = TemperatureCount > 0 ? TemperatureSum / TemperatureCount : null
            };
        }
    }

    private sealed class SampleAccumulator
    {
        private int iCount;
        private double dCpuSum;
        private double dCpuTemperatureSum;
        private int iCpuTemperatureCount;
        private double dMemorySum;
        private double dRxSum;
        private double dTxSum;
        private readonly Dictionary<string, GpuAccumulator> dictGpus = new(StringComparer.Ordinal);

        public DateTimeOffset Timestamp { get; set; }

        public void Add(MetricSample oSample)
        {
            iCount++;
            dCpuSum += oSample.CpuUsagePercent;
            dMemorySum += oSample.Memory.UsagePercent;
            dRxSum += oSample.ReceivedBytesPerSecond;
            dTxSum += oSample.SentBytesPerSecond;

            if (oSample.CpuTemperatureC is double dCpuTemperature)
            {
                dCpuTemperatureSum += dCpuTemperature;
                iCpuTemperatureCount++;
            }

            foreach (GpuReading oGpu in oSample.Gpus)
            {
                if (!dictGpus.TryGetValue(oGpu.Id, out GpuAccumulator? oAccumulator))
                {
                    oAccumulator = new GpuAccumulator();
                    dictGpus[oGpu.Id] = oAccumulator;
                }

                oAccumulator.Add(oGpu);
            }
        }

        public MetricSample ToSample()
        {
            return new MetricSample
            {
                Timestamp = Timestamp,
                CpuUsagePercent = iCount > 0 ? dCpuSum / iCount : 0,
                CpuTemperatureC = iCpuTemperatureCount > 0 ? dCpuTemperatureSum / iCpuTemperatureCount : null,
                Memory = new MemoryReading { UsagePercent = iCount > 0 ? dMemorySum / iCount : 0 },
                ReceivedBytesPerSecond = iCount > 0 ? dRxSum / iCount : 0,
                SentBytesPerSecond = iCount > 0 ? dTxSum / iCount : 0,
                Gpus = dictGpus.Select(o => o.Value.ToReading(o.Key)).ToList()
            };
        }
    }

    /// <summary>删除过旧的历史与日志文件；建议每周执行一次。</summary>
    public int CleanupOldRecords(int iHistoryRetentionDays, int iLogRetentionDays)
    {
        int iDeleted = 0;
        try
        {
            iDeleted += CleanupDirectory(sHistoryDirectory, iHistoryRetentionDays);
            string sLogDirectory = Path.Combine(Path.GetDirectoryName(sHistoryDirectory) ?? ".", "Logs");
            iDeleted += CleanupDirectory(sLogDirectory, iLogRetentionDays);
        }
        catch (Exception oException)
        {
            oLogger.Warn($"清理旧记录失败：{oException.Message}");
        }

        if (iDeleted > 0)
        {
            oLogger.Info($"已清理 {iDeleted} 个过期历史/日志文件");
        }

        return iDeleted;
    }

    private static int CleanupDirectory(string sDirectory, int iRetentionDays)
    {
        if (!Directory.Exists(sDirectory))
        {
            return 0;
        }

        DateTime tsThreshold = DateTime.Now.Date.AddDays(-Math.Max(1, iRetentionDays));
        int iDeleted = 0;
        foreach (string sFile in Directory.EnumerateFiles(sDirectory))
        {
            string sExtension = Path.GetExtension(sFile);
            if (!sExtension.Equals(".json", StringComparison.OrdinalIgnoreCase) &&
                !sExtension.Equals(".jsonl", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (File.GetLastWriteTime(sFile) >= tsThreshold)
            {
                continue;
            }

            try
            {
                File.Delete(sFile);
                iDeleted++;
            }
            catch
            {
                // ignored
            }
        }

        return iDeleted;
    }

    private string GetFilePath(string sDate)
    {
        return Path.Combine(sHistoryDirectory, sDate + ".json");
    }

    private List<PersistedSample> LoadSamples(string sPath)
    {
        if (!File.Exists(sPath))
        {
            return new List<PersistedSample>();
        }

        try
        {
            string sJson = File.ReadAllText(sPath);
            PersistedHistoryFile? oFile = JsonSerializer.Deserialize(sJson, DashboardJsonContext.Default.PersistedHistoryFile);
            return oFile?.Samples ?? new List<PersistedSample>();
        }
        catch (Exception oException)
        {
            oLogger.Warn($"历史文件 {Path.GetFileName(sPath)} 解析失败：{oException.Message}");
            return new List<PersistedSample>();
        }
    }

    private static void SaveSamples(string sPath, List<PersistedSample> lstSamples)
    {
        PersistedHistoryFile oFile = new() { Samples = lstSamples };
        string sJson = JsonSerializer.Serialize(oFile, DashboardJsonContext.Default.PersistedHistoryFile);
        string sTempPath = sPath + ".tmp";
        File.WriteAllText(sTempPath, sJson);
        File.Move(sTempPath, sPath, true);
    }
}
