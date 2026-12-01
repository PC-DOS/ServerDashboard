using System.Globalization;
using System.Text.Json;
using ServerDashboard.Logging;
using ServerDashboard.Services;

namespace ServerDashboard.Devices;

public sealed class DeviceInfo
{
    public string Name { get; set; } = string.Empty;
    public string Class { get; set; } = string.Empty;
    public string BusPath { get; set; } = string.Empty;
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
                : await Task.Run(CollectLinux, oCancellationToken).ConfigureAwait(false);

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

    private DeviceListResponse CollectLinux()
    {
        List<DeviceInfo> lstDevices = new();
        try
        {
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

                        string sName = ReadFirstNonEmpty(
                            Path.Combine(sDeviceDirectory, "product"),
                            Path.Combine(sDeviceDirectory, "manufacturer"),
                            Path.Combine(sDeviceDirectory, "interface"));
                        if (string.IsNullOrWhiteSpace(sName))
                        {
                            sName = ReadUeventValue(Path.Combine(sDeviceDirectory, "uevent"), "PRODUCT")
                                   ?? ReadUeventValue(Path.Combine(sDeviceDirectory, "uevent"), "DRIVER")
                                   ?? Path.GetFileName(sDeviceDirectory);
                        }

                        string sClass = ReadUeventValue(Path.Combine(sDeviceDirectory, "uevent"), "DEVTYPE")
                                        ?? Path.GetFileName(sBusDirectory);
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
