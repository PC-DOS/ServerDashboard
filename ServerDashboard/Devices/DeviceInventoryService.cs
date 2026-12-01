using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerDashboard.Logging;
using ServerDashboard.Services;

namespace ServerDashboard.Devices;

public sealed class DeviceInfo
{
    public string Name { get; set; } = string.Empty;
    public string Class { get; set; } = string.Empty;
    public string BusPath { get; set; } = string.Empty;
    public string ParentBusPath { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
}

public sealed class DeviceListResponse
{
    public DateTimeOffset RefreshedAt { get; set; }
    public int Total { get; set; }
    public string? Note { get; set; }
    public List<DeviceInfo> Devices { get; set; } = new();
}

/// <summary>设备清单：Windows PnP / Linux sysfs，缓存 1 小时后异步刷新。</summary>
public sealed class DeviceInventoryService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(1);
    private readonly AppLogger oLogger;
    private readonly CommandRunner oCommandRunner;
    private readonly SemaphoreSlim oGate = new(1, 1);
    private DeviceListResponse? oCached;
    private DateTimeOffset tsCachedAt = DateTimeOffset.MinValue;

    public DeviceInventoryService(AppLogger oLogger, CommandRunner oCommandRunner)
    {
        this.oLogger = oLogger;
        this.oCommandRunner = oCommandRunner;
    }

    public async Task<DeviceListResponse> GetAsync(bool bForceRefresh = false, CancellationToken oCancellationToken = default)
    {
        if (!bForceRefresh && oCached != null && DateTimeOffset.UtcNow - tsCachedAt < CacheTtl)
        {
            return oCached;
        }

        await oGate.WaitAsync(oCancellationToken).ConfigureAwait(false);
        try
        {
            if (!bForceRefresh && oCached != null && DateTimeOffset.UtcNow - tsCachedAt < CacheTtl)
            {
                return oCached;
            }

            DeviceListResponse oResponse = OperatingSystem.IsWindows()
                ? await CollectWindowsAsync(oCancellationToken).ConfigureAwait(false)
                : await CollectLinuxAsync(oCancellationToken).ConfigureAwait(false);

            oCached = oResponse;
            tsCachedAt = DateTimeOffset.UtcNow;
            return oResponse;
        }
        finally
        {
            oGate.Release();
        }
    }

    private async Task<DeviceListResponse> CollectWindowsAsync(CancellationToken oCancellationToken)
    {
        const string sScript = """
$ErrorActionPreference = 'SilentlyContinue'
$rows = @()
$pnp = Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue
if ($pnp) {
    foreach ($d in $pnp) {
        $rows += [pscustomobject]@{
            Name = [string]$d.FriendlyName
            Class = [string]$d.Class
            BusPath = [string]$d.InstanceId
            Status = [string]$d.Status
        }
    }
} else {
    foreach ($d in Get-CimInstance Win32_PnPEntity -ErrorAction SilentlyContinue) {
        $rows += [pscustomobject]@{
            Name = [string]$d.Name
            Class = [string]$d.PNPClass
            BusPath = [string]$d.DeviceID
            Status = [string]$d.Status
        }
    }
}
@($rows) | ConvertTo-Json -Compress -Depth 3
""";

        try
        {
            using CancellationTokenSource oCts = CancellationTokenSource.CreateLinkedTokenSource(oCancellationToken);
            oCts.CancelAfter(TimeSpan.FromSeconds(20));
            CommandResult oResult = await oCommandRunner.RunDirectLargeAsync(
                "powershell.exe",
                new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", sScript },
                oCts.Token).ConfigureAwait(false);

            string? sJson = ExtractJson(oResult.Output);
            if (string.IsNullOrWhiteSpace(sJson))
            {
                return EmptyResponse("读取 Windows 设备列表超时或不可用");
            }

            List<DeviceInfo> lstDevices = new();
            using JsonDocument oDocument = JsonDocument.Parse(sJson);
            if (oDocument.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement oItem in oDocument.RootElement.EnumerateArray())
                {
                    string sName = GetString(oItem, "Name");
                    string sBusPath = GetString(oItem, "BusPath");
                    if (string.IsNullOrWhiteSpace(sName) && string.IsNullOrWhiteSpace(sBusPath))
                    {
                        continue;
                    }

                    lstDevices.Add(new DeviceInfo
                    {
                        Name = string.IsNullOrWhiteSpace(sName) ? sBusPath : sName,
                        Class = GetString(oItem, "Class"),
                        BusPath = sBusPath,
                        Status = GetString(oItem, "Status")
                    });
                }
            }

            await ApplyWindowsParentsAsync(lstDevices, oCancellationToken).ConfigureAwait(false);

            lstDevices = lstDevices
                .OrderBy(o => o.Class, StringComparer.OrdinalIgnoreCase)
                .ThenBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
                .Take(3000)
                .ToList();

            return new DeviceListResponse
            {
                RefreshedAt = DateTimeOffset.Now,
                Total = lstDevices.Count,
                Devices = lstDevices
            };
        }
        catch (OperationCanceledException)
        {
            return EmptyResponse("读取 Windows 设备列表超时");
        }
        catch (Exception oException)
        {
            oLogger.Warn($"读取 Windows 设备列表失败：{oException.Message}");
            return EmptyResponse("读取 Windows 设备列表失败");
        }
    }

    private async Task ApplyWindowsParentsAsync(List<DeviceInfo> lstDevices, CancellationToken oCancellationToken)
    {
        try
        {
            using CancellationTokenSource oCts = CancellationTokenSource.CreateLinkedTokenSource(oCancellationToken);
            oCts.CancelAfter(TimeSpan.FromSeconds(8));
            CommandResult oResult = await oCommandRunner.RunDirectLargeAsync(
                "pnputil.exe",
                new[] { "/enum-devices", "/relations", "/connected" },
                oCts.Token).ConfigureAwait(false);
            if (!oResult.Success || string.IsNullOrWhiteSpace(oResult.Output))
            {
                return;
            }

            Dictionary<string, string> dictParents = new(StringComparer.OrdinalIgnoreCase);
            string? sCurrent = null;
            foreach (string sLine in oResult.Output.Split('\n'))
            {
                string sTrimmed = sLine.Trim();
                if (sTrimmed.StartsWith("Instance ID:", StringComparison.OrdinalIgnoreCase))
                {
                    sCurrent = sTrimmed["Instance ID:".Length..].Trim();
                }
                else if (sCurrent != null && sTrimmed.StartsWith("Parent:", StringComparison.OrdinalIgnoreCase))
                {
                    string sParent = sTrimmed["Parent:".Length..].Trim();
                    if (!string.IsNullOrWhiteSpace(sParent))
                    {
                        dictParents[sCurrent] = sParent;
                    }
                }
            }

            foreach (DeviceInfo oDevice in lstDevices)
            {
                if (dictParents.TryGetValue(oDevice.BusPath, out string? sParent))
                {
                    oDevice.ParentBusPath = sParent;
                }
            }
        }
        catch (Exception oException)
        {
            oLogger.Info($"pnputil 设备父级关系不可用：{oException.Message}");
        }
    }

    private async Task<DeviceListResponse> CollectLinuxAsync(CancellationToken oCancellationToken)
    {
        List<DeviceInfo> lstDevices = new();
        try
        {
            Task<Dictionary<string, PciDeviceName>> oPciTask = ReadPciNamesAsync(oCancellationToken);
            Task<Dictionary<string, string>> oUsbTask = ReadUsbNamesAsync(oCancellationToken);
            Dictionary<string, PciDeviceName> dictPci = await oPciTask.ConfigureAwait(false);
            Dictionary<string, string> dictUsb = await oUsbTask.ConfigureAwait(false);

            foreach (string sBusDirectory in Directory.EnumerateDirectories("/sys/bus"))
            {
                string sBus = Path.GetFileName(sBusDirectory);
                IEnumerable<string> lstEntries;
                try
                {
                    lstEntries = Directory.EnumerateFileSystemEntries(Path.Combine(sBusDirectory, "devices"));
                }
                catch
                {
                    continue;
                }

                foreach (string sEntry in lstEntries)
                {
                    if (lstDevices.Count >= 3000)
                    {
                        break;
                    }

                    try
                    {
                        string sDeviceDirectory = sEntry;
                        FileSystemInfo? oTarget = Directory.ResolveLinkTarget(sEntry, returnFinalTarget: true);
                        if (oTarget != null)
                        {
                            sDeviceDirectory = oTarget.FullName;
                        }

                        string sPciAddress = sBus.Equals("pci", StringComparison.OrdinalIgnoreCase)
                            ? FindPciAddress(sDeviceDirectory)
                            : string.Empty;
                        dictPci.TryGetValue(sPciAddress, out PciDeviceName? oPci);
                        string sUsbKey = sBus.Equals("usb", StringComparison.OrdinalIgnoreCase)
                            ? ReadUsbKey(sDeviceDirectory)
                            : string.Empty;
                        dictUsb.TryGetValue(sUsbKey, out string? sUsbName);

                        string sProduct = ReadFirstNonEmpty(
                            Path.Combine(sDeviceDirectory, "product"),
                            Path.Combine(sDeviceDirectory, "manufacturer"),
                            Path.Combine(sDeviceDirectory, "interface"),
                            Path.Combine(sDeviceDirectory, "device", "model"),
                            Path.Combine(sDeviceDirectory, "device", "product"),
                            Path.Combine(sDeviceDirectory, "device", "name"),
                            Path.Combine(sDeviceDirectory, "model"),
                            Path.Combine(sDeviceDirectory, "name"));
                        string sVendorId = ReadFirstNonEmpty(Path.Combine(sDeviceDirectory, "idVendor"));
                        string sProductId = ReadFirstNonEmpty(Path.Combine(sDeviceDirectory, "idProduct"));
                        string sUeventProduct = ReadUeventValue(Path.Combine(sDeviceDirectory, "uevent"), "PRODUCT") ?? string.Empty;
                        string sPciId = ReadUeventValue(Path.Combine(sDeviceDirectory, "uevent"), "PCI_ID") ?? string.Empty;
                        string sDevType = ReadUeventValue(Path.Combine(sDeviceDirectory, "uevent"), "DEVTYPE") ?? string.Empty;
                        string sDriver = ReadUeventValue(Path.Combine(sDeviceDirectory, "uevent"), "DRIVER") ?? string.Empty;
                        string sSubsystem = ReadSubsystem(sDeviceDirectory);

                        string sName = oPci?.Name
                                       ?? sUsbName
                                       ?? sProduct;
                        if (string.IsNullOrWhiteSpace(sName))
                        {
                            sName = !string.IsNullOrWhiteSpace(sPciId)
                                ? $"{sBus} {sPciId}"
                                : !string.IsNullOrWhiteSpace(sVendorId)
                                    ? $"{sBus} {sVendorId}:{sProductId}"
                                    : !string.IsNullOrWhiteSpace(sUeventProduct)
                                        ? $"{sBus} {sUeventProduct}"
                                        : $"{sBus} {Path.GetFileName(sDeviceDirectory)}";
                        }

                        if (!string.IsNullOrWhiteSpace(sDriver) &&
                            sName.Equals(sDriver, StringComparison.OrdinalIgnoreCase))
                        {
                            string sDescriptor = !string.IsNullOrWhiteSpace(sPciId) ? sPciId : sDriver;
                            sName = $"{sBus} {sDescriptor}".Trim();
                        }

                        string sClass = oPci?.Class
                                        ?? (!string.IsNullOrWhiteSpace(sDevType)
                                            ? sDevType
                                            : !string.IsNullOrWhiteSpace(sSubsystem) ? sSubsystem : sBus);

                        lstDevices.Add(new DeviceInfo
                        {
                            Name = sName,
                            Class = sClass,
                            BusPath = sDeviceDirectory,
                            Status = "present"
                        });
                    }
                    catch
                    {
                        // ignored
                    }
                }
            }

            HashSet<string> setPaths = lstDevices
                .Select(o => o.BusPath)
                .Where(o => !string.IsNullOrWhiteSpace(o))
                .ToHashSet(StringComparer.Ordinal);
            lstDevices = lstDevices
                .GroupBy(o => o.BusPath, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToList();

            foreach (DeviceInfo oDevice in lstDevices)
            {
                string? sParent = Path.GetDirectoryName(oDevice.BusPath);
                while (!string.IsNullOrWhiteSpace(sParent) && !setPaths.Contains(sParent))
                {
                    sParent = Path.GetDirectoryName(sParent);
                }

                oDevice.ParentBusPath = sParent ?? string.Empty;
            }

            lstDevices = lstDevices
                .OrderBy(o => o.Class, StringComparer.OrdinalIgnoreCase)
                .ThenBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
                .Take(3000)
                .ToList();

            return new DeviceListResponse
            {
                RefreshedAt = DateTimeOffset.Now,
                Total = lstDevices.Count,
                Devices = lstDevices
            };
        }
        catch (Exception oException)
        {
            oLogger.Warn($"读取 Linux 设备列表失败：{oException.Message}");
            return EmptyResponse("读取 Linux 设备列表失败");
        }
    }

    private async Task<Dictionary<string, PciDeviceName>> ReadPciNamesAsync(CancellationToken oCancellationToken)
    {
        Dictionary<string, PciDeviceName> dict = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using CancellationTokenSource oCts = CancellationTokenSource.CreateLinkedTokenSource(oCancellationToken);
            oCts.CancelAfter(TimeSpan.FromSeconds(8));
            CommandResult oResult = await oCommandRunner.RunDirectAsync(
                "lspci",
                new[] { "-D" },
                oCts.Token).ConfigureAwait(false);
            if (!oResult.Success || string.IsNullOrWhiteSpace(oResult.Output))
            {
                return dict;
            }

            foreach (string sLine in oResult.Output.Split('\n'))
            {
                string sTrimmed = sLine.Trim();
                int iSpace = sTrimmed.IndexOf(' ');
                if (iSpace <= 0)
                {
                    continue;
                }

                string sAddress = sTrimmed[..iSpace];
                string sRest = sTrimmed[(iSpace + 1)..];
                int iColon = sRest.IndexOf(": ", StringComparison.Ordinal);
                if (iColon <= 0)
                {
                    continue;
                }

                dict[sAddress] = new PciDeviceName(
                    sRest[(iColon + 2)..].Trim(),
                    sRest[..iColon].Trim());
            }
        }
        catch (Exception oException)
        {
            oLogger.Info($"lspci 不可用，将使用 sysfs 信息：{oException.Message}");
        }

        return dict;
    }

    private async Task<Dictionary<string, string>> ReadUsbNamesAsync(CancellationToken oCancellationToken)
    {
        Dictionary<string, string> dict = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using CancellationTokenSource oCts = CancellationTokenSource.CreateLinkedTokenSource(oCancellationToken);
            oCts.CancelAfter(TimeSpan.FromSeconds(8));
            CommandResult oResult = await oCommandRunner.RunDirectAsync(
                "lsusb",
                Array.Empty<string>(),
                oCts.Token).ConfigureAwait(false);
            if (!oResult.Success || string.IsNullOrWhiteSpace(oResult.Output))
            {
                return dict;
            }

            foreach (string sLine in oResult.Output.Split('\n'))
            {
                Match oMatch = Regex.Match(
                    sLine,
                    @"^Bus\s+(\d+)\s+Device\s+(\d+):\s+ID\s+[0-9a-fA-F]+:[0-9a-fA-F]+\s*(.*)$",
                    RegexOptions.CultureInvariant);
                if (!oMatch.Success)
                {
                    continue;
                }

                string sBus = NormalizeUsbNumber(oMatch.Groups[1].Value);
                string sDevice = NormalizeUsbNumber(oMatch.Groups[2].Value);
                string sName = oMatch.Groups[3].Value.Trim();
                if (!string.IsNullOrWhiteSpace(sName))
                {
                    dict[$"{sBus}:{sDevice}"] = sName;
                }
            }
        }
        catch (Exception oException)
        {
            oLogger.Info($"lsusb 不可用，将使用 sysfs 信息：{oException.Message}");
        }

        return dict;
    }

    private static string ReadUsbKey(string sDeviceDirectory)
    {
        string sBus = ReadFirstNonEmpty(Path.Combine(sDeviceDirectory, "busnum"));
        string sDevice = ReadFirstNonEmpty(Path.Combine(sDeviceDirectory, "devnum"));
        return string.IsNullOrWhiteSpace(sBus) || string.IsNullOrWhiteSpace(sDevice)
            ? string.Empty
            : $"{NormalizeUsbNumber(sBus)}:{NormalizeUsbNumber(sDevice)}";
    }

    private static string NormalizeUsbNumber(string sValue)
    {
        return int.TryParse(sValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iValue)
            ? iValue.ToString("D3", CultureInfo.InvariantCulture)
            : sValue;
    }

    private static string FindPciAddress(string sDeviceDirectory)
    {
        string[] arrParts = sDeviceDirectory.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (arrParts.Length == 0)
        {
            return string.Empty;
        }

        string sLastPart = arrParts[^1];
        return Regex.IsMatch(sLastPart, @"^[0-9a-fA-F]{4}:[0-9a-fA-F]{2}:[0-9a-fA-F]{2}\.[0-7]$")
            ? sLastPart
            : string.Empty;
    }

    private static string ReadSubsystem(string sDeviceDirectory)
    {
        try
        {
            FileSystemInfo? oTarget = Directory.ResolveLinkTarget(
                Path.Combine(sDeviceDirectory, "subsystem"),
                returnFinalTarget: true);
            return oTarget?.Name ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private sealed record PciDeviceName(string Name, string Class);

    private static string ReadFirstNonEmpty(params string[] arrPaths)
    {
        foreach (string sPath in arrPaths)
        {
            try
            {
                if (File.Exists(sPath))
                {
                    string sValue = File.ReadAllText(sPath).Trim();
                    if (!string.IsNullOrWhiteSpace(sValue))
                    {
                        return sValue;
                    }
                }
            }
            catch
            {
                // ignored
            }
        }

        return string.Empty;
    }

    private static string? ReadUeventValue(string sPath, string sKey)
    {
        try
        {
            foreach (string sLine in File.ReadLines(sPath))
            {
                if (sLine.StartsWith(sKey + "=", StringComparison.Ordinal))
                {
                    return sLine[(sKey.Length + 1)..].Trim();
                }
            }
        }
        catch
        {
            // ignored
        }

        return null;
    }

    private static DeviceListResponse EmptyResponse(string sNote)
    {
        return new DeviceListResponse
        {
            RefreshedAt = DateTimeOffset.Now,
            Total = 0,
            Note = sNote,
            Devices = new List<DeviceInfo>()
        };
    }

    private static string? ExtractJson(string? sOutput)
    {
        if (string.IsNullOrWhiteSpace(sOutput))
        {
            return null;
        }

        int iArray = sOutput.IndexOf('[');
        int iObject = sOutput.IndexOf('{');
        int iStart = iArray >= 0 && (iObject < 0 || iArray < iObject) ? iArray : iObject;
        char cEnd = iStart == iArray ? ']' : '}';
        int iEnd = sOutput.LastIndexOf(cEnd);
        return iStart >= 0 && iEnd > iStart ? sOutput[iStart..(iEnd + 1)] : null;
    }

    private static string GetString(JsonElement oElement, string sName)
    {
        return oElement.TryGetProperty(sName, out JsonElement oValue) && oValue.ValueKind == JsonValueKind.String
            ? oValue.GetString() ?? string.Empty
            : string.Empty;
    }
}
