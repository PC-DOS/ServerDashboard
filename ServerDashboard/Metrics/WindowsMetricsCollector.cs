using System.Globalization;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace ServerDashboard.Metrics;

/// <summary>Windows 平台指标采集（P/Invoke；CPU 温度通过 ACPI/WMI 尽力读取）。</summary>
public sealed class WindowsMetricsCollector : IPlatformMetrics
{
    private const int ErrorInsufficientBuffer = 122;

    private long lPreviousIdle;
    private long lPreviousKernel;
    private long lPreviousUser;
    private bool bHasPreviousCpuSample;

    private readonly object oCpuTemperatureLock = new();
    private DateTime tsLastCpuTemperatureQuery = DateTime.MinValue;
    private double? dCachedCpuTemperature;
    private bool bCpuTemperatureQueryFailed;

    private readonly object oNetworkLock = new();
    private List<NetworkInterface> lstNetworkInterfaces = new();
    private DateTime tsNetworkCache = DateTime.MinValue;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;

        public readonly long ToInt64() => ((long)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationshipType, IntPtr buffer, ref uint returnLength);

    [DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();

    public CpuStaticInfo GetCpuInfo()
    {
        string sModel = ReadProcessorName();
        int iLogical = Environment.ProcessorCount;
        int iPhysical = ReadPhysicalCoreCount();

        if (iPhysical <= 0 || iPhysical > iLogical)
        {
            iPhysical = iLogical;
        }

        double? dBaseMHz = ReadProcessorBaseFrequency();
        return new CpuStaticInfo
        {
            Model = sModel,
            PhysicalCores = iPhysical,
            LogicalCores = iLogical,
            BaseFrequencyMHz = dBaseMHz
        };
    }

    private static string ReadProcessorName()
    {
        try
        {
            using Microsoft.Win32.RegistryKey? oKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? sName = oKey?.GetValue("ProcessorNameString") as string;
            if (!string.IsNullOrWhiteSpace(sName))
            {
                return string.Join(' ', sName.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            }
        }
        catch
        {
            // ignored
        }

        string? sIdentifier = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
        return string.IsNullOrWhiteSpace(sIdentifier) ? "未知处理器" : sIdentifier;
    }

    private static double? ReadProcessorBaseFrequency()
    {
        try
        {
            using Microsoft.Win32.RegistryKey? oKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (oKey?.GetValue("~MHz") is int iMHz && iMHz > 0)
            {
                return iMHz;
            }
        }
        catch
        {
            // ignored
        }

        return null;
    }

    private static int ReadPhysicalCoreCount()
    {
        try
        {
            uint uLength = 0;
            GetLogicalProcessorInformationEx(0, IntPtr.Zero, ref uLength);
            if (uLength == 0)
            {
                return 0;
            }

            IntPtr pBuffer = Marshal.AllocHGlobal((int)uLength);
            try
            {
                if (!GetLogicalProcessorInformationEx(0, pBuffer, ref uLength))
                {
                    return 0;
                }

                int iTotalLength = (int)uLength;
                int iOffset = 0;
                int iCores = 0;
                while (iOffset + 8 <= iTotalLength)
                {
                    int iRelationship = Marshal.ReadInt32(pBuffer, iOffset);
                    int iSize = Marshal.ReadInt32(pBuffer, iOffset + 4);
                    if (iSize <= 0 || iOffset + iSize > iTotalLength)
                    {
                        break;
                    }

                    if (iRelationship == 0)
                    {
                        iCores++;
                    }

                    iOffset += iSize;
                }

                return iCores;
            }
            finally
            {
                Marshal.FreeHGlobal(pBuffer);
            }
        }
        catch
        {
            return 0;
        }
    }

    public double ReadCpuUsage()
    {
        if (!GetSystemTimes(out FileTime oIdle, out FileTime oKernel, out FileTime oUser))
        {
            return 0;
        }

        long lIdle = oIdle.ToInt64();
        long lKernel = oKernel.ToInt64();
        long lUser = oUser.ToInt64();

        if (!bHasPreviousCpuSample)
        {
            lPreviousIdle = lIdle;
            lPreviousKernel = lKernel;
            lPreviousUser = lUser;
            bHasPreviousCpuSample = true;
            return 0;
        }

        long lIdleDelta = lIdle - lPreviousIdle;
        long lKernelDelta = lKernel - lPreviousKernel;
        long lUserDelta = lUser - lPreviousUser;

        lPreviousIdle = lIdle;
        lPreviousKernel = lKernel;
        lPreviousUser = lUser;

        long lTotalDelta = lKernelDelta + lUserDelta;
        if (lTotalDelta <= 0)
        {
            return 0;
        }

        double dUsage = (1.0d - (double)lIdleDelta / lTotalDelta) * 100.0d;
        return Math.Clamp(dUsage, 0.0d, 100.0d);
    }

    public double? ReadCpuTemperature()
    {
        lock (oCpuTemperatureLock)
        {
            TimeSpan tsQueryInterval = bCpuTemperatureQueryFailed
                ? TimeSpan.FromSeconds(60)
                : TimeSpan.FromSeconds(15);
            if (DateTime.UtcNow - tsLastCpuTemperatureQuery < tsQueryInterval)
            {
                return dCachedCpuTemperature;
            }

            tsLastCpuTemperatureQuery = DateTime.UtcNow;
            double? dTemperature = null;
            try
            {
                ManagementScope oScope = new(@"\\.\root\wmi");
                using ManagementObjectSearcher oSearcher = new(
                    oScope,
                    new ObjectQuery("SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"));

                foreach (ManagementBaseObject oObject in oSearcher.Get())
                {
                    using (oObject)
                    {
                        object? oValue = oObject["CurrentTemperature"];
                        if (oValue == null)
                        {
                            continue;
                        }

                        double dTenthsKelvin = Convert.ToDouble(oValue, CultureInfo.InvariantCulture);
                        double dCelsius = dTenthsKelvin / 10.0d - 273.15d;
                        if (dCelsius > 0 && dCelsius < 150)
                        {
                            dTemperature = dTemperature == null ? dCelsius : Math.Max(dTemperature.Value, dCelsius);
                        }
                    }
                }
            }
            catch
            {
                dTemperature = null;
            }

            bCpuTemperatureQueryFailed = dTemperature == null;
            dCachedCpuTemperature = dTemperature;
            return dCachedCpuTemperature;
        }
    }

    public MemoryReading ReadMemory()
    {
        MemoryStatusEx oStatus = new()
        {
            Length = (uint)Marshal.SizeOf<MemoryStatusEx>()
        };

        if (!GlobalMemoryStatusEx(ref oStatus))
        {
            return new MemoryReading();
        }

        ulong uTotal = oStatus.TotalPhys;
        ulong uAvailable = oStatus.AvailPhys;
        ulong uUsed = uTotal >= uAvailable ? uTotal - uAvailable : 0;
        ulong uSwapTotal = oStatus.TotalPageFile;
        ulong uSwapUsed = oStatus.TotalPageFile >= oStatus.AvailPageFile ? oStatus.TotalPageFile - oStatus.AvailPageFile : 0;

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
                // 接口可能在两次采样之间被移除。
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

        List<NetworkInterface> lstPhysical = lstCandidates
            .Where(o => IsPhysicalType(o.NetworkInterfaceType))
            .Where(o => !IsVirtualLike(o))
            .ToList();

        if (lstPhysical.Count > 0)
        {
            return lstPhysical;
        }

        List<NetworkInterface> lstNonVirtual = lstCandidates
            .Where(o => !IsVirtualLike(o))
            .ToList();

        return lstNonVirtual.Count > 0 ? lstNonVirtual : lstCandidates;
    }

    private static bool IsPhysicalType(NetworkInterfaceType oType)
    {
        return oType is NetworkInterfaceType.Ethernet
            or NetworkInterfaceType.GigabitEthernet
            or NetworkInterfaceType.FastEthernetFx
            or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.Wireless80211;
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

    private static bool IsVirtualLike(NetworkInterface oInterface)
    {
        string sName = oInterface.Name ?? string.Empty;
        string sDescription = oInterface.Description ?? string.Empty;

        string[] arrNamePrefixes = { "vEthernet", "Loopback", "Teredo", "isatap", "6to4", "Tailscale", "WireGuard" };
        if (arrNamePrefixes.Any(sPrefix => sName.StartsWith(sPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        string[] arrDescriptionKeywords =
        {
            "Virtual", "Hyper-V", "VMware", "VirtualBox", "TAP-Windows",
            "WireGuard", "Tailscale", "Loopback", "Teredo", "isatap"
        };
        return arrDescriptionKeywords.Any(sKeyword => sDescription.Contains(sKeyword, StringComparison.OrdinalIgnoreCase));
    }

    public string GetOsName()
    {
        try
        {
            using Microsoft.Win32.RegistryKey? oKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (oKey != null)
            {
                string sProduct = oKey.GetValue("ProductName") as string ?? "Windows";
                string sVersion = oKey.GetValue("DisplayVersion") as string
                                  ?? oKey.GetValue("ReleaseId") as string
                                  ?? string.Empty;
                string sBuild = oKey.GetValue("CurrentBuildNumber") as string ?? string.Empty;
                string sEdition = $"{sProduct} {sVersion}".Trim();
                return string.IsNullOrWhiteSpace(sBuild) ? sEdition : $"{sEdition} (Build {sBuild})";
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
        return GetTickCount64() / 1000.0d;
    }
}
