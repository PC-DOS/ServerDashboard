using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using ServerDashboard.Logging;

namespace ServerDashboard.Metrics;

/// <summary>
/// GPU 指标采集：
/// - NVIDIA：优先使用 nvidia-smi（Windows/Linux 通用），可同时获得型号、显存和利用率；
/// - Linux AMD：读取 /sys/class/drm 下的 amdgpu 计数器；
/// - Windows 其他显卡：读取注册表中的型号与显存容量，无法获取实时利用率时返回 null；
/// - Linux Intel 等显卡：读取 sysfs/lspci 中的基础信息，无法获取实时利用率时返回 null。
/// </summary>
public sealed class GpuCollector
{
    private static readonly Regex CardRegex = new(@"^card\d+$", RegexOptions.Compiled);
    private static readonly Regex SubKeyRegex = new(@"^\d{4}$", RegexOptions.Compiled);

    private readonly AppLogger oLogger;
    private readonly object oLock = new();
    private List<GpuReading> lstStaticAdapters = new();
    private DateTime tsStaticRefresh = DateTime.MinValue;
    private string? sNvidiaSmiPath;
    private bool bNvidiaSmiChecked;
    private List<GpuReading>? lstNvidiaCache;
    private DateTime tsNvidiaCache = DateTime.MinValue;
    private DateTime tsLastNvidiaErrorLog = DateTime.MinValue;
    private readonly Dictionary<string, string> dictLspciNames = new(StringComparer.OrdinalIgnoreCase);

    public GpuCollector(AppLogger oLogger)
    {
        this.oLogger = oLogger;
    }

    public IReadOnlyList<GpuReading> GetGpus()
    {
        lock (oLock)
        {
            try
            {
                if (DateTime.UtcNow - tsStaticRefresh > TimeSpan.FromSeconds(60))
                {
                    lstStaticAdapters = OperatingSystem.IsWindows() ? ReadWindowsAdapters() : ReadLinuxAdapters();
                    tsStaticRefresh = DateTime.UtcNow;
                }

                List<GpuReading>? lstNvidia = TryReadNvidia();
                List<GpuReading> lstResult = new();

                if (lstNvidia is { Count: > 0 })
                {
                    lstResult.AddRange(lstNvidia);
                }

                foreach (GpuReading oAdapter in lstStaticAdapters)
                {
                    if (lstNvidia is { Count: > 0 } &&
                        (oAdapter.Vendor.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                         oAdapter.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    lstResult.Add(oAdapter);
                }

                return lstResult;
            }
            catch (Exception oException)
            {
                oLogger.Error("采集 GPU 信息失败", oException);
                return lstStaticAdapters;
            }
        }
    }

    private List<GpuReading> ReadWindowsAdapters()
    {
        List<GpuReading> lstAdapters = new();
        try
        {
            const string sClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using RegistryKey? oClassKey = Registry.LocalMachine.OpenSubKey(sClassKey);
            if (oClassKey == null)
            {
                return lstAdapters;
            }

            foreach (string sSubKeyName in oClassKey.GetSubKeyNames().Where(s => SubKeyRegex.IsMatch(s)).OrderBy(s => s, StringComparer.Ordinal))
            {
                try
                {
                    using RegistryKey? oSubKey = oClassKey.OpenSubKey(sSubKeyName);
                    if (oSubKey == null)
                    {
                        continue;
                    }

                    string sName = (oSubKey.GetValue("DriverDesc") as string ?? string.Empty).Trim();
                    string sVendor = (oSubKey.GetValue("ProviderName") as string ?? string.Empty).Trim();
                    string sDriverVersion = (oSubKey.GetValue("DriverVersion") as string ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(sName) || IsVirtualAdapter(sName, sVendor))
                    {
                        continue;
                    }

                    ulong uVram = 0;
                    object? oMemory = oSubKey.GetValue("HardwareInformation.qwMemorySize");
                    if (oMemory != null)
                    {
                        try
                        {
                            if (oMemory is byte[] arrMemoryBytes && arrMemoryBytes.Length >= 8)
                            {
                                uVram = BitConverter.ToUInt64(arrMemoryBytes, 0);
                            }
                            else
                            {
                                uVram = Convert.ToUInt64(oMemory, CultureInfo.InvariantCulture);
                            }
                        }
                        catch
                        {
                            uVram = 0;
                        }
                    }

                    lstAdapters.Add(new GpuReading
                    {
                        Id = "win-" + sSubKeyName,
                        Name = sName,
                        Vendor = string.IsNullOrWhiteSpace(sVendor) ? "Unknown" : sVendor,
                        DriverVersion = sDriverVersion,
                        TotalVramBytes = uVram,
                        UsedVramBytes = 0,
                        UtilizationPercent = null,
                        VramUsagePercent = null
                    });
                }
                catch
                {
                    // 单个注册表项失败不影响其他 GPU。
                }
            }
        }
        catch (Exception oException)
        {
            oLogger.Warn($"读取 Windows 显卡注册表信息失败：{oException.Message}");
        }

        return lstAdapters;
    }

    private static bool IsVirtualAdapter(string sName, string sVendor)
    {
        string sCombined = sName + " " + sVendor;
        string[] arrVirtualKeywords =
        {
            "Microsoft Basic", "Microsoft Remote", "Microsoft Hyper-V", "Remote Display",
            "Virtual Display", "Todesk", "Parsec", "Citrix", "VMware", "VirtualBox",
            "QXL", "VirtIO", "DameWare", "Splashtop", "Sunshine", "RDP", "ASPEED"
        };

        return arrVirtualKeywords.Any(sKeyword => sCombined.Contains(sKeyword, StringComparison.OrdinalIgnoreCase));
    }

    private List<GpuReading> ReadLinuxAdapters()
    {
        List<GpuReading> lstAdapters = new();
        const string sDrmRoot = "/sys/class/drm";
        if (!Directory.Exists(sDrmRoot))
        {
            return lstAdapters;
        }

        HashSet<string> setVirtualDrivers = new(StringComparer.OrdinalIgnoreCase)
        {
            "simpledrm", "fbdev", "vesafb", "efifb", "vkms", "virtio_gpu", "qxl",
            "vmwgfx", "hyperv_drm", "bochs-drm", "cirrus", "nvidia"
        };

        try
        {
            foreach (string sCardDirectory in Directory.GetDirectories(sDrmRoot).OrderBy(s => s, StringComparer.Ordinal))
            {
                string sCardName = Path.GetFileName(sCardDirectory);
                if (!CardRegex.IsMatch(sCardName))
                {
                    continue;
                }

                string sDeviceDirectory = Path.Combine(sCardDirectory, "device");
                if (!Directory.Exists(sDeviceDirectory))
                {
                    continue;
                }

                string sUevent = TryReadText(Path.Combine(sDeviceDirectory, "uevent")) ?? string.Empty;
                string sDriver = ReadUeventValue(sUevent, "DRIVER");
                if (setVirtualDrivers.Contains(sDriver))
                {
                    continue;
                }

                string sPciSlot = ReadUeventValue(sUevent, "PCI_SLOT_NAME");
                string sPciId = ReadUeventValue(sUevent, "PCI_ID");
                string sVendor = MapVendorName(sPciId);
                string sName = TryReadText(Path.Combine(sDeviceDirectory, "product_name"))?.Trim() ?? string.Empty;

                if (string.IsNullOrWhiteSpace(sName) && !string.IsNullOrWhiteSpace(sPciSlot))
                {
                    sName = GetLspciName(sPciSlot) ?? string.Empty;
                }

                if (string.IsNullOrWhiteSpace(sName))
                {
                    sName = string.IsNullOrWhiteSpace(sPciId)
                        ? $"{sVendor} GPU"
                        : $"{sVendor} GPU ({sPciId})";
                }

                ulong uVramTotal = TryReadUlong(Path.Combine(sDeviceDirectory, "mem_info_vram_total"));
                ulong uVramUsed = TryReadUlong(Path.Combine(sDeviceDirectory, "mem_info_vram_used"));
                double? dUtilization = TryReadDouble(Path.Combine(sDeviceDirectory, "gpu_busy_percent"));
                double? dTemperature = TryReadGpuTemperature(sDeviceDirectory);

                double? dVramUsage = null;
                if (uVramTotal > 0 && uVramUsed <= uVramTotal)
                {
                    dVramUsage = Math.Clamp((double)uVramUsed / uVramTotal * 100.0d, 0, 100);
                }

                lstAdapters.Add(new GpuReading
                {
                    Id = string.IsNullOrWhiteSpace(sPciSlot) ? "linux-" + sCardName : "pci-" + sPciSlot,
                    Name = sName,
                    Vendor = sVendor,
                    DriverVersion = string.Empty,
                    BusId = sPciSlot,
                    TotalVramBytes = uVramTotal,
                    UsedVramBytes = uVramUsed,
                    UtilizationPercent = dUtilization,
                    VramUsagePercent = dVramUsage,
                    TemperatureC = dTemperature
                });
            }
        }
        catch (Exception oException)
        {
            oLogger.Warn($"读取 Linux GPU sysfs 信息失败：{oException.Message}");
        }

        return lstAdapters;
    }

    private List<GpuReading>? TryReadNvidia()
    {
        if (!bNvidiaSmiChecked)
        {
            sNvidiaSmiPath = FindNvidiaSmi();
            bNvidiaSmiChecked = true;
            if (sNvidiaSmiPath == null)
            {
                oLogger.Info("未检测到 nvidia-smi，NVIDIA GPU 将仅显示基础信息或不可用");
            }
            else
            {
                oLogger.Info($"检测到 NVIDIA 工具：{sNvidiaSmiPath}");
            }
        }

        if (sNvidiaSmiPath == null)
        {
            return null;
        }

        if (DateTime.UtcNow - tsNvidiaCache < TimeSpan.FromSeconds(1) && lstNvidiaCache != null)
        {
            return lstNvidiaCache;
        }

        List<GpuReading>? lstParsed = RunNvidiaSmi();
        if (lstParsed != null)
        {
            lstNvidiaCache = lstParsed;
            tsNvidiaCache = DateTime.UtcNow;
            return lstParsed;
        }

        if (DateTime.UtcNow - tsLastNvidiaErrorLog > TimeSpan.FromMinutes(10))
        {
            oLogger.Warn("调用 nvidia-smi 获取 GPU 指标失败，将使用上一次成功结果（如有）");
            tsLastNvidiaErrorLog = DateTime.UtcNow;
        }

        return lstNvidiaCache != null && DateTime.UtcNow - tsNvidiaCache < TimeSpan.FromSeconds(30)
            ? lstNvidiaCache
            : null;
    }

    private List<GpuReading>? RunNvidiaSmi()
    {
        string[] arrFullQuery =
        {
            "--query-gpu=index,uuid,name,memory.total,memory.used,utilization.gpu,temperature.gpu,pci.bus_id,driver_version",
            "--format=csv,noheader,nounits"
        };

        if (TryRunNvidiaSmiQuery(arrFullQuery, out string sOutput))
        {
            List<GpuReading>? lstParsed = ParseNvidiaOutput(sOutput, includeUuid: true, includeBusAndDriver: true);
            if (lstParsed is { Count: > 0 })
            {
                return lstParsed;
            }
        }

        string[] arrFallbackQuery =
        {
            "--query-gpu=index,name,memory.total,memory.used,utilization.gpu,temperature.gpu",
            "--format=csv,noheader,nounits"
        };

        if (TryRunNvidiaSmiQuery(arrFallbackQuery, out string sFallbackOutput))
        {
            return ParseNvidiaOutput(sFallbackOutput, includeUuid: false, includeBusAndDriver: false);
        }

        return null;
    }

    private bool TryRunNvidiaSmiQuery(string[] arrArguments, out string sOutput)
    {
        sOutput = string.Empty;
        try
        {
            ProcessStartInfo oStartInfo = new()
            {
                FileName = sNvidiaSmiPath!,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            foreach (string sArgument in arrArguments)
            {
                oStartInfo.ArgumentList.Add(sArgument);
            }

            using Process oProcess = Process.Start(oStartInfo) ?? throw new InvalidOperationException("无法启动 nvidia-smi");
            Task<string> oOutputTask = oProcess.StandardOutput.ReadToEndAsync();
            Task<string> oErrorTask = oProcess.StandardError.ReadToEndAsync();
            if (!oProcess.WaitForExit(4000))
            {
                try
                {
                    oProcess.Kill(entireProcessTree: true);
                }
                catch
                {
                    // ignored
                }

                return false;
            }

            sOutput = oOutputTask.GetAwaiter().GetResult();
            _ = oErrorTask.GetAwaiter().GetResult();
            return oProcess.ExitCode == 0 && !string.IsNullOrWhiteSpace(sOutput);
        }
        catch
        {
            return false;
        }
    }

    private static List<GpuReading>? ParseNvidiaOutput(string sOutput, bool includeUuid, bool includeBusAndDriver)
    {
        List<GpuReading> lstReadings = new();
        foreach (string sLine in sOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] arrFields = SplitCsv(sLine);
            if (arrFields.Length < 5)
            {
                continue;
            }

            string sIndex = arrFields[0];
            int iField = 1;
            string sUuid = includeUuid ? arrFields[iField++] : string.Empty;
            string sName = arrFields[iField++];
            string sMemoryTotal = arrFields[iField++];
            string sMemoryUsed = arrFields[iField++];
            string sUtilization = arrFields[iField++];
            string sTemperature = arrFields[iField++];
            string sBusId = includeBusAndDriver && iField < arrFields.Length ? arrFields[iField++] : string.Empty;
            string sDriver = includeBusAndDriver && iField < arrFields.Length ? arrFields[iField++] : string.Empty;

            double? dTotalMiB = ParseNullableDouble(sMemoryTotal);
            double? dUsedMiB = ParseNullableDouble(sMemoryUsed);
            double? dUtilization = ParseNullableDouble(sUtilization);
            double? dTemperature = ParseNullableDouble(sTemperature);

            ulong uTotal = dTotalMiB is > 0 ? (ulong)(dTotalMiB.Value * 1024.0d * 1024.0d) : 0;
            ulong uUsed = dUsedMiB is > 0 ? (ulong)(dUsedMiB.Value * 1024.0d * 1024.0d) : 0;

            double? dVramUsage = null;
            if (uTotal > 0)
            {
                dVramUsage = Math.Clamp((double)uUsed / uTotal * 100.0d, 0, 100);
            }

            lstReadings.Add(new GpuReading
            {
                Id = string.IsNullOrWhiteSpace(sUuid) ? "nvidia-" + sIndex : sUuid,
                Name = sName,
                Vendor = "NVIDIA",
                DriverVersion = sDriver,
                BusId = sBusId,
                TotalVramBytes = uTotal,
                UsedVramBytes = uUsed,
                UtilizationPercent = dUtilization is null ? null : Math.Clamp(dUtilization.Value, 0, 100),
                VramUsagePercent = dVramUsage,
                TemperatureC = dTemperature is null ? null : Math.Clamp(dTemperature.Value, 0, 150)
            });
        }

        return lstReadings;
    }

    private static string[] SplitCsv(string sLine)
    {
        List<string> lstFields = new();
        StringBuilder oBuilder = new();
        bool bInQuotes = false;
        foreach (char cChar in sLine)
        {
            if (cChar == '"')
            {
                bInQuotes = !bInQuotes;
                continue;
            }

            if (cChar == ',' && !bInQuotes)
            {
                lstFields.Add(oBuilder.ToString().Trim());
                oBuilder.Clear();
                continue;
            }

            oBuilder.Append(cChar);
        }

        lstFields.Add(oBuilder.ToString().Trim());
        return lstFields.ToArray();
    }

    private static double? ParseNullableDouble(string sValue)
    {
        string sNormalized = sValue.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        sNormalized = sNormalized.Replace(",", string.Empty, StringComparison.Ordinal);
        if (double.TryParse(sNormalized, NumberStyles.Float, CultureInfo.InvariantCulture, out double dValue))
        {
            return dValue;
        }

        return null;
    }

    private static string? FindNvidiaSmi()
    {
        string[] arrKnownPaths = OperatingSystem.IsWindows()
            ? new[]
            {
                Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe")
            }
            : new[] { "/usr/bin/nvidia-smi", "/usr/local/bin/nvidia-smi", "/usr/local/nvidia/bin/nvidia-smi" };

        foreach (string sPath in arrKnownPaths)
        {
            if (File.Exists(sPath))
            {
                return sPath;
            }
        }

        string? sPathVariable = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(sPathVariable))
        {
            foreach (string sDirectory in sPathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string sCandidate = Path.Combine(sDirectory.Trim(), OperatingSystem.IsWindows() ? "nvidia-smi.exe" : "nvidia-smi");
                    if (File.Exists(sCandidate))
                    {
                        return sCandidate;
                    }
                }
                catch
                {
                    // ignored
                }
            }
        }

        return null;
    }

    private string? GetLspciName(string sPciSlot)
    {
        if (dictLspciNames.TryGetValue(sPciSlot, out string? sCached))
        {
            return sCached;
        }

        try
        {
            ProcessStartInfo oStartInfo = new()
            {
                FileName = "lspci",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            oStartInfo.ArgumentList.Add("-s");
            oStartInfo.ArgumentList.Add(sPciSlot);
            oStartInfo.ArgumentList.Add("-mm");

            using Process oProcess = Process.Start(oStartInfo) ?? throw new InvalidOperationException();
            Task<string> oOutputTask = oProcess.StandardOutput.ReadToEndAsync();
            if (!oProcess.WaitForExit(2000))
            {
                try
                {
                    oProcess.Kill(entireProcessTree: true);
                }
                catch
                {
                    // ignored
                }

                return null;
            }

            string sOutput = oOutputTask.GetAwaiter().GetResult().Trim();
            MatchCollection oMatches = Regex.Matches(sOutput, "\"([^\"]*)\"");
            if (oMatches.Count >= 3)
            {
                string sName = $"{oMatches[1].Groups[1].Value} {oMatches[2].Groups[1].Value}".Trim();
                if (!string.IsNullOrWhiteSpace(sName))
                {
                    dictLspciNames[sPciSlot] = sName;
                    return sName;
                }
            }
        }
        catch
        {
            // lspci 不是必需依赖。
        }

        return null;
    }

    private static string ReadUeventValue(string sUevent, string sKey)
    {
        foreach (string sLine in sUevent.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (sLine.StartsWith(sKey + "=", StringComparison.Ordinal))
            {
                return sLine[(sKey.Length + 1)..].Trim();
            }
        }

        return string.Empty;
    }

    private static string MapVendorName(string sPciId)
    {
        string sVendorId = sPciId.Split(':', 2)[0].ToLowerInvariant();
        return sVendorId switch
        {
            "1002" => "AMD",
            "10de" => "NVIDIA",
            "8086" => "Intel",
            "1a03" => "ASPEED",
            "102b" => "Matrox",
            _ => "Unknown"
        };
    }

    private static double? TryReadGpuTemperature(string sDeviceDirectory)
    {
        try
        {
            string sHwmonRoot = Path.Combine(sDeviceDirectory, "hwmon");
            if (!Directory.Exists(sHwmonRoot))
            {
                return null;
            }

            double? dBest = null;
            foreach (string sHwmonDirectory in Directory.GetDirectories(sHwmonRoot))
            {
                foreach (string sInputPath in Directory.GetFiles(sHwmonDirectory, "temp*_input"))
                {
                    string? sValue = TryReadText(sInputPath);
                    if (!double.TryParse(sValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double dMillidegrees))
                    {
                        continue;
                    }

                    double dCelsius = dMillidegrees / 1000.0d;
                    if (dCelsius > 0 && dCelsius < 150)
                    {
                        dBest = dBest == null ? dCelsius : Math.Max(dBest.Value, dCelsius);
                    }
                }
            }

            return dBest;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadText(string sPath)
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

    private static ulong TryReadUlong(string sPath)
    {
        string? sValue = TryReadText(sPath);
        return ulong.TryParse(sValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong uValue) ? uValue : 0;
    }

    private static double? TryReadDouble(string sPath)
    {
        string? sValue = TryReadText(sPath);
        if (double.TryParse(sValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double dValue))
        {
            return Math.Clamp(dValue, 0, 100);
        }

        return null;
    }
}
