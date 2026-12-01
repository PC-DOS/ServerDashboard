using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerDashboard.Logging;
using ServerDashboard.Services;

namespace ServerDashboard.Network;

public sealed class ConnectionInfo
{
    public string Protocol { get; set; } = string.Empty;
    public string Direction { get; set; } = string.Empty;
    public string LocalAddress { get; set; } = string.Empty;
    public int LocalPort { get; set; }
    public string RemoteAddress { get; set; } = string.Empty;
    public int RemotePort { get; set; }
    public string State { get; set; } = string.Empty;
    public int Pid { get; set; }
    public string ProcessName { get; set; } = string.Empty;
}

public sealed class ConnectionListResponse
{
    public DateTimeOffset RefreshedAt { get; set; }
    public int Total { get; set; }
    public string? Note { get; set; }
    public List<ConnectionInfo> Connections { get; set; } = new();
}

/// <summary>跨平台网络连接采集（Windows Get-NetTCPConnection / Linux ss）。</summary>
public sealed class NetworkConnectionService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(2);
    private readonly AppLogger oLogger;
    private readonly CommandRunner oCommandRunner;
    private readonly SemaphoreSlim oGate = new(1, 1);
    private ConnectionListResponse? oCached;
    private DateTimeOffset tsCachedAt = DateTimeOffset.MinValue;

    public NetworkConnectionService(AppLogger oLogger, CommandRunner oCommandRunner)
    {
        this.oLogger = oLogger;
        this.oCommandRunner = oCommandRunner;
    }

    public async Task<ConnectionListResponse> GetAsync(bool bForceRefresh = false, CancellationToken oCancellationToken = default)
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

            ConnectionListResponse oResponse = OperatingSystem.IsWindows()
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

    private async Task<ConnectionListResponse> CollectWindowsAsync(CancellationToken oCancellationToken)
    {
        const string sScript = """
$ErrorActionPreference = 'SilentlyContinue'
$procs = @{}
Get-Process | ForEach-Object { $procs[[int]$_.Id] = [string]$_.ProcessName }
$rows = @()
Get-NetTCPConnection -ErrorAction SilentlyContinue | ForEach-Object {
    $rows += [pscustomobject]@{
        Protocol = 'TCP'
        LocalAddress = [string]$_.LocalAddress
        LocalPort = [int]$_.LocalPort
        RemoteAddress = [string]$_.RemoteAddress
        RemotePort = [int]$_.RemotePort
        State = [string]$_.State
        Pid = [int]$_.OwningProcess
        Process = [string]$procs[[int]$_.OwningProcess]
    }
}
Get-NetUDPEndpoint -ErrorAction SilentlyContinue | ForEach-Object {
    $rows += [pscustomobject]@{
        Protocol = 'UDP'
        LocalAddress = [string]$_.LocalAddress
        LocalPort = [int]$_.LocalPort
        RemoteAddress = ''
        RemotePort = 0
        State = 'UDP'
        Pid = [int]$_.OwningProcess
        Process = [string]$procs[[int]$_.OwningProcess]
    }
}
@($rows) | ConvertTo-Json -Compress -Depth 3
""";

        try
        {
            using CancellationTokenSource oCts = CancellationTokenSource.CreateLinkedTokenSource(oCancellationToken);
            oCts.CancelAfter(TimeSpan.FromSeconds(15));
            CommandResult oResult = await oCommandRunner.RunDirectLargeAsync(
                "powershell.exe",
                new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", sScript },
                oCts.Token).ConfigureAwait(false);

            string? sJson = ExtractJson(oResult.Output);
            if (string.IsNullOrWhiteSpace(sJson))
            {
                return EmptyResponse("读取 Windows 网络连接超时或不可用");
            }

            List<ConnectionInfo> lstConnections = new();
            using JsonDocument oDocument = JsonDocument.Parse(sJson);
            if (oDocument.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement oItem in oDocument.RootElement.EnumerateArray())
                {
                    try
                    {
                        lstConnections.Add(new ConnectionInfo
                        {
                            Protocol = GetString(oItem, "Protocol"),
                            LocalAddress = GetString(oItem, "LocalAddress"),
                            LocalPort = GetInt(oItem, "LocalPort"),
                            RemoteAddress = GetString(oItem, "RemoteAddress"),
                            RemotePort = GetInt(oItem, "RemotePort"),
                            State = GetString(oItem, "State"),
                            Pid = GetInt(oItem, "Pid"),
                            ProcessName = GetString(oItem, "Process")
                        });
                    }
                    catch
                    {
                        // ignored
                    }
                }
            }

            HashSet<int> setListenPorts = lstConnections
                .Where(o => o.Protocol == "TCP" && o.State.Equals("Listen", StringComparison.OrdinalIgnoreCase))
                .Select(o => o.LocalPort)
                .ToHashSet();

            foreach (ConnectionInfo oConnection in lstConnections)
            {
                oConnection.Direction = GetDirection(oConnection, setListenPorts);
            }

            lstConnections = lstConnections
                .OrderBy(o => o.Direction)
                .ThenBy(o => o.Protocol)
                .ThenBy(o => o.LocalPort)
                .Take(3000)
                .ToList();

            return new ConnectionListResponse
            {
                RefreshedAt = DateTimeOffset.Now,
                Total = lstConnections.Count,
                Connections = lstConnections
            };
        }
        catch (OperationCanceledException)
        {
            return EmptyResponse("读取 Windows 网络连接超时");
        }
        catch (Exception oException)
        {
            oLogger.Warn($"读取 Windows 网络连接失败：{oException.Message}");
            return EmptyResponse("读取 Windows 网络连接失败");
        }
    }

    private async Task<ConnectionListResponse> CollectLinuxAsync(CancellationToken oCancellationToken)
    {
        string sSsExecutable = File.Exists("/usr/bin/ss")
            ? "/usr/bin/ss"
            : File.Exists("/bin/ss")
                ? "/bin/ss"
                : "ss";

        try
        {
            using CancellationTokenSource oCts = CancellationTokenSource.CreateLinkedTokenSource(oCancellationToken);
            oCts.CancelAfter(TimeSpan.FromSeconds(10));
            CommandResult oResult = await oCommandRunner.RunDirectAsync(
                sSsExecutable,
                new[] { "-H", "-t", "-u", "-a", "-p", "-n" },
                oCts.Token).ConfigureAwait(false);

            if (!oResult.Success || string.IsNullOrWhiteSpace(oResult.Output))
            {
                return EmptyResponse("读取网络连接失败，请确认已安装 iproute2（ss）");
            }

            List<ConnectionInfo> lstConnections = new();
            foreach (string sLine in oResult.Output.Split('\n'))
            {
                string sTrimmed = sLine.Trim();
                if (sTrimmed.Length == 0)
                {
                    continue;
                }

                string[] arrFields = sTrimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (arrFields.Length < 6)
                {
                    continue;
                }

                try
                {
                    string sProtocol = arrFields[0].ToUpperInvariant();
                    string sState = arrFields[1].ToUpperInvariant();
                    string sLocal = arrFields[4];
                    string sPeer = arrFields[5];
                    string sUserPart = string.Join(' ', arrFields.Skip(6));

                    ConnectionInfo oConnection = new()
                    {
                        Protocol = sProtocol,
                        State = MapState(sState),
                        Pid = ParsePid(sUserPart),
                        ProcessName = ParseProcessName(sUserPart)
                    };

                    ParseEndpoint(sLocal, out string sLocalAddress, out int iLocalPort);
                    ParseEndpoint(sPeer, out string sRemoteAddress, out int iRemotePort);
                    oConnection.LocalAddress = sLocalAddress;
                    oConnection.LocalPort = iLocalPort;
                    oConnection.RemoteAddress = sRemoteAddress;
                    oConnection.RemotePort = iRemotePort;
                    lstConnections.Add(oConnection);
                }
                catch
                {
                    // ignored
                }
            }

            HashSet<int> setListenPorts = lstConnections
                .Where(o => o.Protocol == "TCP" && o.State.Equals("LISTEN", StringComparison.OrdinalIgnoreCase))
                .Select(o => o.LocalPort)
                .ToHashSet();

            foreach (ConnectionInfo oConnection in lstConnections)
            {
                oConnection.Direction = GetDirection(oConnection, setListenPorts);
            }

            lstConnections = lstConnections
                .OrderBy(o => o.Direction)
                .ThenBy(o => o.Protocol)
                .ThenBy(o => o.LocalPort)
                .Take(3000)
                .ToList();

            return new ConnectionListResponse
            {
                RefreshedAt = DateTimeOffset.Now,
                Total = lstConnections.Count,
                Connections = lstConnections
            };
        }
        catch (OperationCanceledException)
        {
            return EmptyResponse("读取网络连接超时");
        }
        catch (Exception oException)
        {
            oLogger.Warn($"读取 Linux 网络连接失败：{oException.Message}");
            return EmptyResponse("读取 Linux 网络连接失败");
        }
    }

    private static string GetDirection(ConnectionInfo oConnection, HashSet<int> setListenPorts)
    {
        if (oConnection.Protocol == "UDP")
        {
            return oConnection.RemotePort > 0 ? "UDP" : "监听";
        }

        if (oConnection.State.Equals("LISTEN", StringComparison.OrdinalIgnoreCase) ||
            oConnection.State.Equals("Listen", StringComparison.OrdinalIgnoreCase))
        {
            return "监听";
        }

        if (oConnection.State.Equals("ESTAB", StringComparison.OrdinalIgnoreCase) ||
            oConnection.State.Equals("Established", StringComparison.OrdinalIgnoreCase))
        {
            return setListenPorts.Contains(oConnection.LocalPort) ? "入站" : "出站";
        }

        return "关闭/其他";
    }

    private static string MapState(string sState)
    {
        return sState switch
        {
            "ESTAB" => "ESTAB",
            "UNCONN" => "UNCONN",
            "LISTEN" => "LISTEN",
            _ => sState
        };
    }

    private static int ParsePid(string sUserPart)
    {
        Match oMatch = Regex.Match(sUserPart, @"pid=(\d+)", RegexOptions.CultureInvariant);
        return oMatch.Success && int.TryParse(oMatch.Groups[1].Value, out int iPid) ? iPid : 0;
    }

    private static string ParseProcessName(string sUserPart)
    {
        Match oMatch = Regex.Match(sUserPart, "users:\\(.*?\\(\"([^\"]+)\"", RegexOptions.CultureInvariant);
        return oMatch.Success ? oMatch.Groups[1].Value : string.Empty;
    }

    private static void ParseEndpoint(string sEndpoint, out string sAddress, out int iPort)
    {
        sAddress = sEndpoint;
        iPort = 0;
        int iColon = sEndpoint.LastIndexOf(':');
        if (iColon < 0)
        {
            return;
        }

        sAddress = sEndpoint[..iColon].Trim('[', ']');
        string sPort = sEndpoint[(iColon + 1)..];
        if (sPort != "*" && int.TryParse(sPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iParsed))
        {
            iPort = iParsed;
        }
    }

    private static ConnectionListResponse EmptyResponse(string sNote)
    {
        return new ConnectionListResponse
        {
            RefreshedAt = DateTimeOffset.Now,
            Total = 0,
            Note = sNote,
            Connections = new List<ConnectionInfo>()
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

    private static int GetInt(JsonElement oElement, string sName)
    {
        return oElement.TryGetProperty(sName, out JsonElement oValue) && oValue.TryGetInt32(out int iValue) ? iValue : 0;
    }
}
