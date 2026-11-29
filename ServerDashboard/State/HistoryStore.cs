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
            MemoryUsagePercent = Math.Round(oSample.Memory.UsagePercent, 2),
            ReceivedBytesPerSecond = Math.Round(oSample.ReceivedBytesPerSecond, 2),
            SentBytesPerSecond = Math.Round(oSample.SentBytesPerSecond, 2),
            Gpus = oSample.Gpus.Select(oGpu => new PersistedGpuSample
            {
                Id = oGpu.Id,
                UtilizationPercent = oGpu.UtilizationPercent,
                VramUsagePercent = oGpu.VramUsagePercent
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
            .Select(o => new MetricSample
            {
                Timestamp = o.Timestamp,
                CpuUsagePercent = o.CpuUsagePercent,
                Memory = new MemoryReading { UsagePercent = o.MemoryUsagePercent },
                ReceivedBytesPerSecond = o.ReceivedBytesPerSecond,
                SentBytesPerSecond = o.SentBytesPerSecond,
                Gpus = o.Gpus.Select(oGpu => new GpuReading
                {
                    Id = oGpu.Id,
                    UtilizationPercent = oGpu.UtilizationPercent,
                    VramUsagePercent = oGpu.VramUsagePercent
                }).ToList()
            })
            .ToList();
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
