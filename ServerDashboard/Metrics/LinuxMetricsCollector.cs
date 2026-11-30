using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace ServerDashboard.Metrics;

/// <summary>Linux 平台指标采集：直接读取 /proc 与 /sys，无额外依赖。</summary>
public sealed class LinuxMetricsCollector : IPlatformMetrics
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private long lPreviousTotal;
    private long lPreviousIdle;
    private bool bHasPreviousCpuSample;

    private readonly object oNetworkLock = new();
    private List<NetworkInterface> lstNetworkInterfaces = new();
    private DateTime tsNetworkCache = DateTime.MinValue;

    public CpuStaticInfo GetCpuInfo()
    {
        string sModel = "未知处理器";
        double? dBaseFrequency = null;
        int iLogical = Environment.ProcessorCount;
        HashSet<string> setCoreKeys = new(StringComparer.Ordinal);

        try
        {
            string[] arrLines = File.ReadAllLines("/proc/cpuinfo");
            int iCurrentPhysicalId = -1;
            int iCurrentCoreId = -1;

            foreach (string sLine in arrLines)
            {
                int iColon = sLine.IndexOf(':');
                if (iColon < 0)
                {
                    if (sLine.Length == 0)
                    {
                        if (iCurrentPhysicalId >= 0 && iCurrentCoreId >= 0)
                        {
                            setCoreKeys.Add($"{iCurrentPhysicalId}:{iCurrentCoreId}");
                        }

                        iCurrentPhysicalId = -1;
                        iCurrentCoreId = -1;
                    }

                    continue;
                }

                string sKey = sLine[..iColon].Trim();
                string sValue = sLine[(iColon + 1)..].Trim();

                if (sKey.Equals("model name", StringComparison.OrdinalIgnoreCase) && sModel == "未知处理器")
                {
                    sModel = string.Join(' ', sValue.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                }
                else if (sKey.Equals("physical id", StringComparison.OrdinalIgnoreCase) && int.TryParse(sValue, out int iPhysicalId))
                {
                    iCurrentPhysicalId = iPhysicalId;
                }
                else if (sKey.Equals("core id", StringComparison.OrdinalIgnoreCase) && int.TryParse(sValue, out int iCoreId))
                {
                    iCurrentCoreId = iCoreId;
                }
                else if (sKey.Equals("cpu MHz", StringComparison.OrdinalIgnoreCase) && dBaseFrequency == null &&
                         double.TryParse(sValue, NumberStyles.Float, Invariant, out double dMHz) && dMHz > 0)
                {
                    dBaseFrequency = Math.Round(dMHz);
                }
            }

            if (iCurrentPhysicalId >= 0 && iCurrentCoreId >= 0)
            {
                setCoreKeys.Add($"{iCurrentPhysicalId}:{iCurrentCoreId}");
            }
        }
        catch
        {
            // 保持默认值。
        }

        try
        {
            string sBaseFreqPath = "/sys/devices/system/cpu/cpu0/cpufreq/base_frequency";
            if (File.Exists(sBaseFreqPath) &&
                long.TryParse(File.ReadAllText(sBaseFreqPath).Trim(), NumberStyles.Integer, Invariant, out long lKHz) &&
                lKHz > 0)
            {
                dBaseFrequency = Math.Round(lKHz / 1000.0d);
            }
        }
        catch
        {
            // ignored
        }

        int iPhysical = setCoreKeys.Count > 0 ? setCoreKeys.Count : iLogical;
        if (iPhysical <= 0 || iPhysical > iLogical)
        {
            iPhysical = iLogical;
        }

        return new CpuStaticInfo
        {
            Model = sModel,
            PhysicalCores = iPhysical,
            LogicalCores = iLogical,
            BaseFrequencyMHz = dBaseFrequency
        };
    }

    public double ReadCpuUsage()
    {
        try
        {
            string? sFirstLine = null;
            using (StreamReader oReader = new("/proc/stat"))
            {
                sFirstLine = oReader.ReadLine();
            }

            if (string.IsNullOrWhiteSpace(sFirstLine))
            {
                return 0;
            }

            string[] arrParts = sFirstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (arrParts.Length < 5 || !arrParts[0].Equals("cpu", StringComparison.Ordinal))
            {
                return 0;
            }

            long lUser = ParseLong(arrParts, 1);
            long lNice = ParseLong(arrParts, 2);
            long lSystem = ParseLong(arrParts, 3);
            long lIdle = ParseLong(arrParts, 4);
            long lIOWait = ParseLong(arrParts, 5);
            long lIrq = ParseLong(arrParts, 6);
            long lSoftIrq = ParseLong(arrParts, 7);
            long lSteal = ParseLong(arrParts, 8);

            long lIdleTotal = lIdle + lIOWait;
            long lTotal = lUser + lNice + lSystem + lIdle + lIOWait + lIrq + lSoftIrq + lSteal;

            if (!bHasPreviousCpuSample)
            {
                lPreviousTotal = lTotal;
                lPreviousIdle = lIdleTotal;
                bHasPreviousCpuSample = true;
                return 0;
            }

            long lTotalDelta = lTotal - lPreviousTotal;
            long lIdleDelta = lIdleTotal - lPreviousIdle;
            lPreviousTotal = lTotal;
            lPreviousIdle = lIdleTotal;

            if (lTotalDelta <= 0)
            {
                return 0;
            }

            return Math.Clamp((1.0d - (double)lIdleDelta / lTotalDelta) * 100.0d, 0.0d, 100.0d);
        }
        catch
        {
            return 0;
        }
    }

    public double? ReadCpuTemperature()
    {
        string[] arrPreferredHwmonNames =
        {
            "coretemp", "k10temp", "zenpower", "cpu_thermal", "soc_thermal"
        };

        double? dPreferred = ReadHwmonTemperature(arrPreferredHwmonNames);
        if (dPreferred != null)
        {
            return dPreferred;
        }

        double? dAcpi = ReadHwmonTemperature(new[] { "acpitz" });
        if (dAcpi != null)
        {
            return dAcpi;
        }

        try
        {
            foreach (string sZoneDirectory in Directory.GetDirectories("/sys/class/thermal"))
            {
                if (!Path.GetFileName(sZoneDirectory).StartsWith("thermal_zone", StringComparison.Ordinal))
                {
                    continue;
                }

                string sType = ReadSmallText(Path.Combine(sZoneDirectory, "type")) ?? string.Empty;
                if (!sType.Contains("cpu", StringComparison.OrdinalIgnoreCase) &&
                    !sType.Contains("pkg", StringComparison.OrdinalIgnoreCase) &&
                    !sType.Contains("soc", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                double? dTemperature = ReadMillidegreeCelsius(Path.Combine(sZoneDirectory, "temp"));
                if (dTemperature != null)
                {
                    return dTemperature;
                }
            }
        }
        catch
        {
            // ignored
        }

        return null;
    }

    private static double? ReadHwmonTemperature(string[] arrNames)
    {
        double? dBest = null;
        try
        {
            foreach (string sHwmonDirectory in Directory.GetDirectories("/sys/class/hwmon"))
            {
                string sName = (ReadSmallText(Path.Combine(sHwmonDirectory, "name")) ?? string.Empty).Trim();
                if (!arrNames.Any(sExpected => sName.Equals(sExpected, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                foreach (string sInputPath in Directory.GetFiles(sHwmonDirectory, "temp*_input"))
                {
                    double? dTemperature = ReadMillidegreeCelsius(sInputPath);
                    if (dTemperature != null)
                    {
                        dBest = dBest == null ? dTemperature : Math.Max(dBest.Value, dTemperature.Value);
                    }
                }
            }
        }
        catch
        {
            // ignored
        }

        return dBest;
    }

    private static double? ReadMillidegreeCelsius(string sPath)
    {
        string? sValue = ReadSmallText(sPath);
        if (!double.TryParse(sValue, NumberStyles.Float, Invariant, out double dMillidegrees))
        {
            return null;
        }

        double dCelsius = dMillidegrees / 1000.0d;
        return dCelsius > 0 && dCelsius < 150 ? dCelsius : null;
    }

    private static string? ReadSmallText(string sPath)
    {
        try
        {
            return File.Exists(sPath) ? File.ReadAllText(sPath).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static long ParseLong(string[] arrParts, int iIndex)
    {
        if (iIndex >= arrParts.Length)
        {
            return 0;
        }

        return long.TryParse(arrParts[iIndex], NumberStyles.Integer, Invariant, out long lValue) ? lValue : 0;
    }

    public MemoryReading ReadMemory()
    {
        try
        {
            Dictionary<string, long> dictValues = new(StringComparer.Ordinal);
            foreach (string sLine in File.ReadLines("/proc/meminfo"))
            {
                int iColon = sLine.IndexOf(':');
                if (iColon <= 0)
                {
                    continue;
                }

                string sKey = sLine[..iColon].Trim();
                string sRest = sLine[(iColon + 1)..].Trim();
                string[] arrParts = sRest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (arrParts.Length > 0 &&
                    long.TryParse(arrParts[0], NumberStyles.Integer, Invariant, out long lKB))
                {
                    dictValues[sKey] = lKB * 1024;
                }
            }

            ulong uTotal = GetValue(dictValues, "MemTotal");
            ulong uAvailable = GetValue(dictValues, "MemAvailable");
            if (uAvailable == 0)
            {
                uAvailable = GetValue(dictValues, "MemFree") + GetValue(dictValues, "Buffers") + GetValue(dictValues, "Cached");
            }

            ulong uUsed = uTotal >= uAvailable ? uTotal - uAvailable : 0;
            ulong uSwapTotal = GetValue(dictValues, "SwapTotal");
            ulong uSwapFree = GetValue(dictValues, "SwapFree");
            ulong uSwapUsed = uSwapTotal >= uSwapFree ? uSwapTotal - uSwapFree : 0;

            return new MemoryReading
            {
                TotalBytes = uTotal,
                UsedBytes = uUsed,
                AvailableBytes = uAvailable,
                SwapTotalBytes = uSwapTotal,
                SwapUsedBytes = uSwapUsed,
                UsagePercent = uTotal == 0 ? 0 : Math.Clamp((double)uUsed / uTotal * 100.0d, 0, 100)
            };
        }
        catch
        {
            return new MemoryReading();
        }
    }

    private static ulong GetValue(Dictionary<string, long> dictValues, string sKey)
    {
        return dictValues.TryGetValue(sKey, out long lValue) && lValue > 0 ? (ulong)lValue : 0;
    }

    public (long ReceivedBytes, long SentBytes) ReadNetworkTotals()
    {
        lock (oNetworkLock)
        {
            if (DateTime.UtcNow - tsNetworkCache > TimeSpan.FromSeconds(30) || lstNetworkInterfaces.Count == 0)
            {
                lstNetworkInterfaces = SelectNetworkInterfaces();
                tsNetworkCache = DateTime.UtcNow;
            }
        }

        long lReceived = 0;
        long lSent = 0;
        foreach (NetworkInterface oInterface in lstNetworkInterfaces)
        {
            try
            {
                IPInterfaceStatistics oStats = oInterface.GetIPStatistics();
                lReceived += oStats.BytesReceived;
                lSent += oStats.BytesSent;
            }
            catch
            {
                // ignored
            }
        }

        return (lReceived, lSent);
    }

    private static List<NetworkInterface> SelectNetworkInterfaces()
    {
        List<NetworkInterface> lstCandidates = NetworkInterface.GetAllNetworkInterfaces()
            .Where(o => o.OperationalStatus == OperationalStatus.Up)
            .Where(o => o.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Where(o => o.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
            .ToList();

        List<NetworkInterface> lstAddressed = lstCandidates
            .Where(HasRoutableAddress)
            .ToList();
        if (lstAddressed.Count > 0)
        {
            lstCandidates = lstAddressed;
        }

        List<NetworkInterface> lstFiltered = lstCandidates
            .Where(o => !IsVirtualLinuxInterface(o.Name))
            .Where(o => !IsEnslaved(o.Name))
            .ToList();

        return lstFiltered.Count > 0 ? lstFiltered : lstCandidates;
    }

    private static bool IsVirtualLinuxInterface(string sName)
    {
        string[] arrPrefixes =
        {
            "veth", "docker", "virbr", "br-", "vmnet", "vboxnet", "tun", "tap",
            "wg", "tailscale", "zt", "lo"
        };

        return arrPrefixes.Any(sPrefix => sName.StartsWith(sPrefix, StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasRoutableAddress(NetworkInterface oInterface)
    {
        try
        {
            foreach (UnicastIPAddressInformation oAddressInfo in oInterface.GetIPProperties().UnicastAddresses)
            {
                System.Net.IPAddress oAddress = oAddressInfo.Address;
                if (oAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    string sAddress = oAddress.ToString();
                    if (!System.Net.IPAddress.IsLoopback(oAddress) && !sAddress.StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                else if (oAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 &&
                         !oAddress.IsIPv6LinkLocal && !System.Net.IPAddress.IsLoopback(oAddress))
                {
                    return true;
                }
            }
        }
        catch
        {
            // ignored
        }

        return false;
    }

    private static bool IsEnslaved(string sName)
    {
        try
        {
            return Directory.Exists($"/sys/class/net/{sName}/master");
        }
        catch
        {
            return false;
        }
    }

    public string GetOsName()
    {
        try
        {
            if (File.Exists("/etc/os-release"))
            {
                foreach (string sLine in File.ReadLines("/etc/os-release"))
                {
                    if (!sLine.StartsWith("PRETTY_NAME=", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string sValue = sLine["PRETTY_NAME=".Length..].Trim().Trim('"');
                    if (!string.IsNullOrWhiteSpace(sValue))
                    {
                        return sValue;
                    }
                }
            }
        }
        catch
        {
            // ignored
        }

        return RuntimeInformation.OSDescription;
    }

    public double GetUptimeSeconds()
    {
        try
        {
            string sContent = File.ReadAllText("/proc/uptime").Trim();
            string sFirst = sContent.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "0";
            return double.TryParse(sFirst, NumberStyles.Float, Invariant, out double dSeconds) ? dSeconds : 0;
        }
        catch
        {
            return 0;
        }
    }
}
