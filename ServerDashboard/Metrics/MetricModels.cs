namespace ServerDashboard.Metrics;

/// <summary>CPU 静态信息。</summary>
public sealed class CpuStaticInfo
{
    public string Model { get; set; } = "未知处理器";
    public int PhysicalCores { get; set; }
    public int LogicalCores { get; set; }
    public double? BaseFrequencyMHz { get; set; }
}

/// <summary>内存读数。</summary>
public sealed class MemoryReading
{
    public ulong TotalBytes { get; set; }
    public ulong UsedBytes { get; set; }
    public ulong AvailableBytes { get; set; }
    public ulong SwapTotalBytes { get; set; }
    public ulong SwapUsedBytes { get; set; }
    public double UsagePercent { get; set; }
}

/// <summary>单个 GPU 的读数；无法获取的指标为 null。</summary>
public sealed class GpuReading
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = "未知 GPU";
    public string Vendor { get; set; } = string.Empty;
    public string DriverVersion { get; set; } = string.Empty;
    public string BusId { get; set; } = string.Empty;
    public ulong TotalVramBytes { get; set; }
    public ulong UsedVramBytes { get; set; }
    public double? UtilizationPercent { get; set; }
    public double? VramUsagePercent { get; set; }
    public double? TemperatureC { get; set; }
}

/// <summary>主机静态信息。</summary>
public sealed class HostInfo
{
    public string HostName { get; set; } = string.Empty;
    public string OsName { get; set; } = string.Empty;
    public string Kernel { get; set; } = string.Empty;
    public string Architecture { get; set; } = string.Empty;
    public bool IsElevated { get; set; }
    public DateTimeOffset StartedAt { get; set; }
}

/// <summary>一次采样得到的原始数据。</summary>
public sealed class SystemReading
{
    public double CpuUsagePercent { get; set; }
    public double? CpuTemperatureC { get; set; }
    public MemoryReading Memory { get; set; } = new();
    public List<GpuReading> Gpus { get; set; } = new();
    public long TotalReceivedBytes { get; set; }
    public long TotalSentBytes { get; set; }
}

/// <summary>平台相关指标采集接口。</summary>
public interface IPlatformMetrics
{
    CpuStaticInfo GetCpuInfo();
    double ReadCpuUsage();
    double? ReadCpuTemperature();
    MemoryReading ReadMemory();
    (long ReceivedBytes, long SentBytes) ReadNetworkTotals();
    string GetOsName();
    double GetUptimeSeconds();
}
