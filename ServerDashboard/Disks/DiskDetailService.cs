using System.Globalization;
using System.Text.Json;
using ServerDashboard.Logging;
using ServerDashboard.Services;

namespace ServerDashboard.Disks;

/// <summary>
/// 读取已挂载卷的详细信息和 SMART 健康数据。
/// Windows 使用 Storage Reliability 计数器（PowerShell），Linux 使用 smartctl。
/// 两者都是可选能力：未安装工具或设备不支持时仍返回基础信息。
/// </summary>
public sealed class DiskDetailService
{
    private readonly DiskService oDiskService;
    private readonly CommandRunner oCommandRunner;
    private readonly AppLogger oLogger;

    public DiskDetailService(DiskService oDiskService, CommandRunner oCommandRunner, AppLogger oLogger)
    {
        this.oDiskService = oDiskService;
        this.oCommandRunner = oCommandRunner;
        this.oLogger = oLogger;
    }

    public async Task<DiskDetailSnapshot> GetDetailAsync(DiskDetailRequest oRequest, CancellationToken oCancellationToken = default)
    {
        DiskSnapshot oSnapshot = await oDiskService.GetSnapshotAsync(bForceRefresh: true, oCancellationToken).ConfigureAwait(false);
        MountedVolume? oVolume = oSnapshot.Volumes.FirstOrDefault(o =>
            (!string.IsNullOrWhiteSpace(oRequest.Device) && string.Equals(o.Device, oRequest.Device, StringComparison.Ordinal)) ||
            (!string.IsNullOrWhiteSpace(oRequest.MountPoint) && string.Equals(o.MountPoint, oRequest.MountPoint, StringComparison.Ordinal)));

        if (oVolume == null)
        {
            return new DiskDetailSnapshot
            {
                Success = false,
                Message = "未找到指定的已挂载卷，磁盘可能已被移除。"
            };
        }

        DiskDetailSnapshot oResult = new()
        {
            Success = true,
            Volume = oVolume,
            DevicePath = GetDevicePath(oVolume),
            PhysicalDevice = oVolume.Device
        };

        try
        {
            if (OperatingSystem.IsWindows())
            {
                await ReadWindowsSmartAsync(oVolume, oResult, oCancellationToken).ConfigureAwait(false);
            }
            else if (OperatingSystem.IsLinux())
            {
                await ReadLinuxSmartAsync(oVolume, oResult, oCancellationToken).ConfigureAwait(false);
            }
            else
            {
                oResult.Smart.Message = "当前操作系统不支持 SMART 信息读取。";
            }
        }
        catch (Exception oException)
        {
            oLogger.Warn($"读取磁盘详细信息失败（{oVolume.Device}）：{oException.Message}");
            oResult.Smart.Message = $"读取 SMART 信息失败：{oException.Message}";
        }

        return oResult;
    }

    private static string GetDevicePath(MountedVolume oVolume)
    {
        if (OperatingSystem.IsWindows())
        {
            string sDevice = oVolume.Device.Trim();
            return sDevice.Length == 2 && char.IsAsciiLetter(sDevice[0]) && sDevice[1] == ':'
                ? @"\\.\" + sDevice
                : sDevice;
        }

        return oVolume.Device;
    }

    private async Task ReadWindowsSmartAsync(MountedVolume oVolume, DiskDetailSnapshot oResult, CancellationToken oCancellationToken)
    {
        string sDrive = oVolume.Device.Trim();
        if (sDrive.Length != 2 || !char.IsAsciiLetter(sDrive[0]) || sDrive[1] != ':')
        {
            oResult.Smart.Message = "该卷不是本地驱动器盘符，无法读取 SMART 信息。";
            return;
        }

        string sLetter = sDrive[0].ToString().ToUpperInvariant();
        string sScript = """
$ErrorActionPreference = 'Stop'
$result = [ordered]@{
    Success = $false
    Message = ''
    Model = ''
    Serial = ''
    Firmware = ''
    MediaType = ''
    BusType = ''
    Health = ''
    OperationalStatus = ''
    DiskNumber = $null
    Size = $null
    Temperature = $null
    PowerOnHours = $null
    Wear = $null
    ReadErrors = $null
    WriteErrors = $null
}
try {
    $letter = '__LETTER__'
    $partition = Get-Partition -DriveLetter $letter -ErrorAction Stop
    $disk = $partition | Get-Disk -ErrorAction Stop
    $physicalDisk = $disk | Get-PhysicalDisk -ErrorAction Stop
    $reliability = $physicalDisk | Get-StorageReliabilityCounter -ErrorAction SilentlyContinue

    $result.Success = $true
    $result.Model = [string]$physicalDisk.FriendlyName
    $result.Serial = [string]$physicalDisk.SerialNumber
    $result.Firmware = [string]$physicalDisk.FirmwareVersion
    $result.MediaType = [string]$physicalDisk.MediaType
    $result.BusType = [string]$physicalDisk.BusType
    $result.Health = [string]$physicalDisk.HealthStatus
    $result.OperationalStatus = [string]$physicalDisk.OperationalStatus
    $result.DiskNumber = $disk.Number
    $result.Size = $physicalDisk.Size
    if ($reliability) {
        if ($reliability.Temperature -gt 0) { $result.Temperature = $reliability.Temperature }
        if ($null -ne $reliability.PowerOnHours) { $result.PowerOnHours = $reliability.PowerOnHours }
        if ($null -ne $reliability.Wear) { $result.Wear = $reliability.Wear }
        if ($null -ne $reliability.ReadErrorsTotal) { $result.ReadErrors = $reliability.ReadErrorsTotal }
        if ($null -ne $reliability.WriteErrorsTotal) { $result.WriteErrors = $reliability.WriteErrorsTotal }
    }
} catch {
    $result.Message = $_.Exception.Message
}
$result | ConvertTo-Json -Compress
""".Replace("__LETTER__", sLetter, StringComparison.Ordinal);

        CommandResult oCommandResult = await oCommandRunner.RunDirectAsync(
            "powershell.exe",
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", sScript },
            oCancellationToken).ConfigureAwait(false);

        string? sJson = ExtractJson(oCommandResult.Output);
        if (string.IsNullOrWhiteSpace(sJson))
        {
            oResult.Smart.Message = string.IsNullOrWhiteSpace(oCommandResult.Output)
                ? "Windows 存储可靠性计数器不可用。"
                : oCommandResult.Output.Trim();
            return;
        }

        using JsonDocument oDocument = JsonDocument.Parse(sJson);
        JsonElement oRoot = oDocument.RootElement;
        oResult.Smart.Supported = true;
        oResult.Smart.Model = GetString(oRoot, "Model");
        oResult.Smart.SerialNumber = GetString(oRoot, "Serial");
        oResult.Smart.FirmwareVersion = GetString(oRoot, "Firmware");
        oResult.Smart.MediaType = GetString(oRoot, "MediaType");
        oResult.Smart.BusType = GetString(oRoot, "BusType");
        oResult.Smart.Health = GetString(oRoot, "Health");
        oResult.Smart.TemperatureC = GetNumber(oRoot, "Temperature");
        oResult.Smart.PowerOnHours = GetNumber(oRoot, "PowerOnHours");
        oResult.Smart.WearPercent = GetNumber(oRoot, "Wear");
        oResult.Smart.ReadErrors = GetLong(oRoot, "ReadErrors");
        oResult.Smart.WriteErrors = GetLong(oRoot, "WriteErrors");

        double? dDiskNumber = GetNumber(oRoot, "DiskNumber");
        if (dDiskNumber != null)
        {
            oResult.PhysicalDevice = @"\\.\PhysicalDrive" + ((int)dDiskNumber.Value).ToString(CultureInfo.InvariantCulture);
        }

        bool bSuccess = GetBoolean(oRoot, "Success");
        if (!bSuccess)
        {
            oResult.Smart.Supported = false;
            oResult.Smart.Message = GetString(oRoot, "Message");
            return;
        }

        oResult.Smart.Available = !string.IsNullOrWhiteSpace(oResult.Smart.Health) ||
                                   oResult.Smart.TemperatureC != null ||
                                   oResult.Smart.PowerOnHours != null ||
                                   !string.IsNullOrWhiteSpace(oResult.Smart.SerialNumber);
        oResult.Smart.Message = oResult.Smart.Available
            ? "Windows 通过 Storage Reliability 计数器读取，未提供完整 SMART 属性表。"
            : "该设备未提供 SMART/存储可靠性数据。";
    }

    private async Task ReadLinuxSmartAsync(MountedVolume oVolume, DiskDetailSnapshot oResult, CancellationToken oCancellationToken)
    {
        string? sSmartctlPath = FindExecutable("smartctl", "/usr/sbin/smartctl", "/usr/bin/smartctl", "/sbin/smartctl", "/usr/local/sbin/smartctl");
        if (string.IsNullOrWhiteSpace(sSmartctlPath))
        {
            oResult.Smart.Message = "未安装 smartmontools（smartctl），无法读取 SMART 信息。";
            return;
        }

        string sTarget = await ResolvePhysicalDeviceAsync(oVolume.Device, oCancellationToken).ConfigureAwait(false);
        oResult.PhysicalDevice = sTarget;

        CommandResult oCommandResult = await oCommandRunner.RunDirectAsync(
            sSmartctlPath!,
            new[] { "-j", "-a", sTarget },
            oCancellationToken).ConfigureAwait(false);

        string? sJson = ExtractJson(oCommandResult.Output);
        if (string.IsNullOrWhiteSpace(sJson))
        {
            oResult.Smart.Message = string.IsNullOrWhiteSpace(oCommandResult.Output)
                ? "smartctl 未返回数据。"
                : oCommandResult.Output.Trim();
            return;
        }

        using JsonDocument oDocument = JsonDocument.Parse(sJson);
        JsonElement oRoot = oDocument.RootElement;
        oResult.Smart.Supported = true;
        oResult.Smart.Model = GetString(oRoot, "model_name");
        if (string.IsNullOrWhiteSpace(oResult.Smart.Model))
        {
            oResult.Smart.Model = oVolume.Model;
        }

        oResult.Smart.SerialNumber = GetString(oRoot, "serial_number");
        oResult.Smart.FirmwareVersion = GetString(oRoot, "firmware_version");
        oResult.Smart.BusType = GetString(oRoot, "device", "type");
        double? dRotationRate = GetNumber(oRoot, "rotation_rate");
        if (dRotationRate != null)
        {
            oResult.Smart.MediaType = dRotationRate > 0 ? "HDD" : "SSD";
        }

        bool? bSmartPassed = GetBooleanOrNull(oRoot, "smart_status", "passed");
        oResult.Smart.Health = bSmartPassed switch
        {
            true => "Healthy",
            false => "FAILED",
            null => "未知"
        };

        oResult.Smart.TemperatureC = GetNumber(oRoot, "temperature", "current")
                                     ?? GetNumber(oRoot, "nvme_smart_health_information_log", "temperature");
        oResult.Smart.PowerOnHours = GetNumber(oRoot, "power_on_time", "hours")
                                     ?? GetNumber(oRoot, "nvme_smart_health_information_log", "power_on_hours");
        oResult.Smart.WearPercent = GetNumber(oRoot, "nvme_smart_health_information_log", "percentage_used");

        if (oRoot.TryGetProperty("ata_smart_attributes", out JsonElement oAttributes) &&
            oAttributes.ValueKind == JsonValueKind.Object &&
            oAttributes.TryGetProperty("table", out JsonElement oTable) &&
            oTable.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement oAttribute in oTable.EnumerateArray())
            {
                int iId = (int)(GetNumber(oAttribute, "id") ?? 0);
                string sName = GetString(oAttribute, "name");
                if (iId <= 0 && string.IsNullOrWhiteSpace(sName))
                {
                    continue;
                }

                string sRaw = string.Empty;
                if (oAttribute.TryGetProperty("raw", out JsonElement oRaw) && oRaw.ValueKind == JsonValueKind.Object)
                {
                    sRaw = GetString(oRaw, "string");
                    if (string.IsNullOrWhiteSpace(sRaw))
                    {
                        double? dRaw = GetNumber(oRaw, "value");
                        if (dRaw != null)
                        {
                            sRaw = dRaw.Value.ToString("0.###", CultureInfo.InvariantCulture);
                        }
                    }
                }

                oResult.Smart.Attributes.Add(new DiskSmartAttribute
                {
                    Id = iId,
                    Name = sName,
                    Value = GetNumber(oAttribute, "value"),
                    Worst = GetNumber(oAttribute, "worst"),
                    Threshold = GetNumber(oAttribute, "thresh"),
                    Raw = sRaw,
                    WhenFailed = GetString(oAttribute, "when_failed")
                });
            }
        }

        oResult.Smart.Available = bSmartPassed != null ||
                                   oResult.Smart.TemperatureC != null ||
                                   oResult.Smart.PowerOnHours != null ||
                                   oResult.Smart.Attributes.Count > 0 ||
                                   !string.IsNullOrWhiteSpace(oResult.Smart.SerialNumber);

        oResult.Smart.Message = oResult.Smart.Available
            ? string.Empty
            : "smartctl 已执行，但该设备未返回可用的 SMART 数据。";
    }

    private async Task<string> ResolvePhysicalDeviceAsync(string sDevice, CancellationToken oCancellationToken)
    {
        if (!sDevice.StartsWith("/dev/", StringComparison.Ordinal) ||
            sDevice.Contains("..", StringComparison.Ordinal))
        {
            return sDevice;
        }

        try
        {
            CommandResult oResult = await oCommandRunner.RunDirectAsync(
                "lsblk",
                new[] { "-no", "PKNAME", sDevice },
                oCancellationToken).ConfigureAwait(false);

            string? sParent = oResult.Output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(sParent) &&
                sParent.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
            {
                return "/dev/" + sParent;
            }
        }
        catch
        {
            // 保留原始设备路径。
        }

        return sDevice;
    }

    private static string? FindExecutable(string sName, params string[] arrKnownPaths)
    {
        foreach (string sPath in arrKnownPaths)
        {
            if (File.Exists(sPath))
            {
                return sPath;
            }
        }

        string? sPathVariable = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(sPathVariable))
        {
            return null;
        }

        foreach (string sDirectory in sPathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string sCandidate = Path.Combine(sDirectory.Trim(), sName);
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

        return null;
    }

    private static string? ExtractJson(string? sOutput)
    {
        if (string.IsNullOrWhiteSpace(sOutput))
        {
            return null;
        }

        int iStart = sOutput.IndexOf('{');
        int iEnd = sOutput.LastIndexOf('}');
        return iStart >= 0 && iEnd > iStart ? sOutput[iStart..(iEnd + 1)] : null;
    }

    private static string GetString(JsonElement oElement, params string[] arrPath)
    {
        JsonElement? oValue = GetProperty(oElement, arrPath);
        if (oValue == null)
        {
            return string.Empty;
        }

        return oValue.Value.ValueKind switch
        {
            JsonValueKind.String => oValue.Value.GetString()?.Trim() ?? string.Empty,
            JsonValueKind.Number => oValue.Value.ToString(),
            JsonValueKind.True => "True",
            JsonValueKind.False => "False",
            _ => string.Empty
        };
    }

    private static double? GetNumber(JsonElement oElement, params string[] arrPath)
    {
        JsonElement? oValue = GetProperty(oElement, arrPath);
        if (oValue == null)
        {
            return null;
        }

        if (oValue.Value.ValueKind == JsonValueKind.Number)
        {
            return oValue.Value.TryGetDouble(out double dValue) ? dValue : null;
        }

        if (oValue.Value.ValueKind == JsonValueKind.String &&
            double.TryParse(oValue.Value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dParsed))
        {
            return dParsed;
        }

        return null;
    }

    private static long? GetLong(JsonElement oElement, params string[] arrPath)
    {
        double? dValue = GetNumber(oElement, arrPath);
        return dValue == null ? null : (long)dValue.Value;
    }

    private static bool GetBoolean(JsonElement oElement, params string[] arrPath)
    {
        return GetBooleanOrNull(oElement, arrPath) ?? false;
    }

    private static bool? GetBooleanOrNull(JsonElement oElement, params string[] arrPath)
    {
        JsonElement? oValue = GetProperty(oElement, arrPath);
        if (oValue == null)
        {
            return null;
        }

        return oValue.Value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static JsonElement? GetProperty(JsonElement oElement, params string[] arrPath)
    {
        JsonElement oCurrent = oElement;
        foreach (string sName in arrPath)
        {
            if (oCurrent.ValueKind != JsonValueKind.Object || !oCurrent.TryGetProperty(sName, out JsonElement oNext))
            {
                return null;
            }

            oCurrent = oNext;
        }

        return oCurrent;
    }
}
