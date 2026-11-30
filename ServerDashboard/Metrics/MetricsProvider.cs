using System.Globalization;
using System.Runtime.InteropServices;
using ServerDashboard.Security;

namespace ServerDashboard.Metrics;

/// <summary>
/// 平台指标门面：选择 Windows/Linux 实现并缓存静态信息。
/// </summary>
public sealed class MetricsProvider
{
    private readonly IPlatformMetrics oPlatform;
    private readonly CpuStaticInfo oCpuInfo;
    private readonly string sOsName;
    private readonly DateTimeOffset tsStartedAt = DateTimeOffset.Now;

    public MetricsProvider()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            oPlatform = new WindowsMetricsCollector();
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            oPlatform = new LinuxMetricsCollector();
        }
        else
        {
            oPlatform = new LinuxMetricsCollector();
        }

        oCpuInfo = oPlatform.GetCpuInfo();
        sOsName = oPlatform.GetOsName();
    }

    public CpuStaticInfo CpuInfo => oCpuInfo;
    public string OsName => sOsName;

    public double ReadCpuUsage() => oPlatform.ReadCpuUsage();

    public double? ReadCpuTemperature() => oPlatform.ReadCpuTemperature();

    public MemoryReading ReadMemory() => oPlatform.ReadMemory();

    public (long ReceivedBytes, long SentBytes) ReadNetworkTotals() => oPlatform.ReadNetworkTotals();

    public double GetUptimeSeconds() => oPlatform.GetUptimeSeconds();

    public HostInfo GetHostInfo()
    {
        return new HostInfo
        {
            HostName = Environment.MachineName,
            OsName = sOsName,
            Kernel = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
            IsElevated = PrivilegeCheck.IsElevated(),
            StartedAt = tsStartedAt
        };
    }

    /// <summary>用于 UI 展示的友好架构文本。</summary>
    public static string GetFriendlyArchitecture(string sArchitecture)
    {
        return sArchitecture.ToLowerInvariant() switch
        {
            "x64" => "x86-64",
            "arm64" => "ARM64",
            "x86" => "x86",
            _ => sArchitecture
        };
    }

    public static string FormatFrequency(double? dMHz)
    {
        if (dMHz is null or <= 0)
        {
            return "—";
        }

        return dMHz >= 1000
            ? string.Format(CultureInfo.InvariantCulture, "{0:0.00} GHz", dMHz / 1000.0d)
            : string.Format(CultureInfo.InvariantCulture, "{0:0} MHz", dMHz);
    }
}
