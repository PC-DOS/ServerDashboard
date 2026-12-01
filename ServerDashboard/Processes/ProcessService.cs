using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ServerDashboard.Logging;
using ServerDashboard.Services;

namespace ServerDashboard.Processes;

public sealed class ProcessInfo
{
    public int Pid { get; set; }
    public int ParentPid { get; set; }
    public string Name { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
    public string CommandLine { get; set; } = string.Empty;
    public string User { get; set; } = string.Empty;
    public double CpuPercent { get; set; }
    public double CpuSeconds { get; set; }
    public ulong MemoryBytes { get; set; }
    public string State { get; set; } = string.Empty;
}

public sealed class ProcessListResponse
{
    public DateTimeOffset RefreshedAt { get; set; }
    public int Total { get; set; }
    public string? Note { get; set; }
    public List<ProcessInfo> Processes { get; set; } = new();
}

public sealed class ProcessKillRequest
{
    public List<int> Pids { get; set; } = new();
}

public sealed class ProcessKillItem
{
    public int Pid { get; set; }
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class ProcessKillResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public List<ProcessKillItem> Results { get; set; } = new();
}

/// <summary>跨平台进程采集；CPU 百分比通过相邻两次采样的 CPU 时间差计算。</summary>
public sealed class ProcessService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(2);

    private readonly AppLogger oLogger;
    private readonly CommandRunner oCommandRunner;
    private readonly SemaphoreSlim oGate = new(1, 1);
    private readonly Dictionary<int, CpuSample> dictCpuSamples = new();
    private ProcessListResponse? oCached;
    private DateTimeOffset tsCachedAt = DateTimeOffset.MinValue;

    public ProcessService(AppLogger oLogger, CommandRunner oCommandRunner)
    {
        this.oLogger = oLogger;
        this.oCommandRunner = oCommandRunner;
    }

    public async Task<ProcessListResponse> GetAsync(bool bForceRefresh = false, CancellationToken oCancellationToken = default)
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

            ProcessListResponse oResponse = OperatingSystem.IsWindows()
                ? await CollectWindowsAsync(oCancellationToken).ConfigureAwait(false)
                : await CollectLinuxAsync(oCancellationToken).ConfigureAwait(false);

            ApplyCpuPercent(oResponse);
            oCached = oResponse;
            tsCachedAt = DateTimeOffset.UtcNow;
            return oResponse;
        }
        finally
        {
            oGate.Release();
        }
    }

    public ProcessKillResponse Kill(IReadOnlyList<int> lstPids)
    {
        ProcessKillResponse oResponse = new();
        List<int> lstSafePids = lstPids
            .Where(pid => pid > 0)
            .Distinct()
            .Take(200)
            .ToList();

        if (lstSafePids.Count == 0)
        {
            oResponse.Message = "未选择有效进程";
            return oResponse;
        }

        foreach (int iPid in lstSafePids)
        {
            ProcessKillItem oItem = new() { Pid = iPid };
            if (iPid == Environment.ProcessId)
            {
                oItem.Message = "拒绝对看板自身进程执行结束操作";
            }
            else if (!OperatingSystem.IsWindows() && iPid == 1)
            {
                oItem.Message = "拒绝结束 PID 1";
            }
            else
            {
                try
                {
                    using Process oProcess = Process.GetProcessById(iPid);
                    oItem.Message = $"正在结束 {oProcess.ProcessName}";
                    oProcess.Kill(entireProcessTree: true);
                    oItem.Success = true;
                    oItem.Message = "已发送结束请求";
                }
                catch (Exception oException)
                {
                    oItem.Message = oException.Message;
                }
            }

            oResponse.Results.Add(oItem);
        }

        int iSuccess = oResponse.Results.Count(o => o.Success);
        oResponse.Success = iSuccess > 0;
        oResponse.Message = $"已处理 {oResponse.Results.Count} 个进程，成功 {iSuccess} 个";
        oLogger.Info($"进程结束请求：{oResponse.Message}");
        return oResponse;
    }

    private async Task<ProcessListResponse> CollectWindowsAsync(CancellationToken oCancellationToken)
    {
        const string sScript = """
$ErrorActionPreference = 'SilentlyContinue'
$cim = @{}
Get-CimInstance Win32_Process | ForEach-Object { $cim[[int]$_.ProcessId] = $_ }
try { $procs = Get-Process -IncludeUserName -ErrorAction Stop } catch { $procs = Get-Process }
$rows = @()
foreach ($p in $procs) {
    try {
        $ci = $null
        if ($cim.ContainsKey([int]$p.Id)) { $ci = $cim[[int]$p.Id] }
        $rows += [pscustomobject]@{
            Pid = [int]$p.Id
            ParentPid = if ($ci) { [int]$ci.ParentProcessId } else { 0 }
            Name = [string]$p.ProcessName
            Exe = if ($ci -and $ci.ExecutablePath) { [string]$ci.ExecutablePath } else { [string]$p.Path }
            CommandLine = if ($ci) { [string]$ci.CommandLine } else { '' }
            User = [string]$p.UserName
            CpuSeconds = if ($null -ne $p.CPU) { [double]$p.CPU } else { 0 }
            MemoryBytes = if ($null -ne $p.WorkingSet64) { [double]$p.WorkingSet64 } else { 0 }
        }
    } catch { }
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
                return EmptyResponse("读取 Windows 进程列表超时或不可用");
            }

            List<ProcessInfo> lstProcesses = ParseWindowsProcesses(sJson);
            return new ProcessListResponse
            {
                RefreshedAt = DateTimeOffset.Now,
                Total = lstProcesses.Count,
                Processes = lstProcesses
            };
        }
        catch (OperationCanceledException)
        {
            return EmptyResponse("读取 Windows 进程列表超时");
        }
        catch (Exception oException)
        {
            oLogger.Warn($"读取 Windows 进程列表失败：{oException.Message}");
            return EmptyResponse("读取 Windows 进程列表失败");
        }
    }

    private static List<ProcessInfo> ParseWindowsProcesses(string sJson)
    {
        List<ProcessInfo> lstResult = new();
        using JsonDocument oDocument = JsonDocument.Parse(sJson);
        if (oDocument.RootElement.ValueKind != JsonValueKind.Array)
        {
            return lstResult;
        }

        foreach (JsonElement oItem in oDocument.RootElement.EnumerateArray())
        {
            try
            {
                int iPid = GetInt(oItem, "Pid");
                if (iPid <= 0)
                {
                    continue;
                }

                lstResult.Add(new ProcessInfo
                {
                    Pid = iPid,
                    ParentPid = GetInt(oItem, "ParentPid"),
                    Name = Trim(GetString(oItem, "Name"), 256),
                    ExecutablePath = Trim(GetString(oItem, "Exe"), 1024),
                    CommandLine = Trim(GetString(oItem, "CommandLine"), 4000),
                    User = Trim(GetString(oItem, "User"), 256),
                    CpuSeconds = GetDouble(oItem, "CpuSeconds"),
                    MemoryBytes = (ulong)Math.Max(0, GetDouble(oItem, "MemoryBytes")),
                    State = string.Empty
                });
            }
            catch
            {
                // 忽略单个进程。
            }
        }

        lstResult.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return lstResult;
    }

    private async Task<ProcessListResponse> CollectLinuxAsync(CancellationToken oCancellationToken)
    {
        try
        {
            Dictionary<uint, string> dictUsers = ReadLinuxUsers();
            List<ProcessInfo> lstProcesses = new();
            IEnumerable<string> lstDirectories;
            try
            {
                lstDirectories = Directory.EnumerateDirectories("/proc");
            }
            catch (Exception oException)
            {
                oLogger.Warn($"枚举 /proc 失败：{oException.Message}");
                return EmptyResponse("无法读取 Linux /proc");
            }

            foreach (string sDirectory in lstDirectories)
            {
                if (oCancellationToken.IsCancellationRequested || lstProcesses.Count >= 3000)
                {
                    break;
                }

                string sName = Path.GetFileName(sDirectory);
                if (!int.TryParse(sName, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iPid) || iPid <= 0)
                {
                    continue;
                }

                try
                {
                    string sStatPath = Path.Combine(sDirectory, "stat");
                    if (!File.Exists(sStatPath))
                    {
                        continue;
                    }

                    string sStat = await File.ReadAllTextAsync(sStatPath, oCancellationToken).ConfigureAwait(false);
                    int iClose = sStat.LastIndexOf(')');
                    if (iClose < 0 || iClose + 2 >= sStat.Length)
                    {
                        continue;
                    }

                    string[] arrFields = sStat[(iClose + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (arrFields.Length < 22)
                    {
                        continue;
                    }

                    string sState = arrFields[0];
                    int iParentPid = ParseInt(arrFields[1]);
                    double dCpuSeconds = (ParseLong(arrFields[11]) + ParseLong(arrFields[12])) / 100.0d;
                    ulong uMemory = (ulong)Math.Max(0, ParseLong(arrFields[21])) * 4096UL;

                    string sCommandLine = string.Empty;
                    try
                    {
                        sCommandLine = (await File.ReadAllTextAsync(Path.Combine(sDirectory, "cmdline"), oCancellationToken).ConfigureAwait(false))
                            .Replace('\0', ' ')
                            .Trim();
                    }
                    catch
                    {
                        // ignored
                    }

                    string sExe = string.Empty;
                    try
                    {
                        FileSystemInfo? oTarget = File.ResolveLinkTarget(Path.Combine(sDirectory, "exe"), returnFinalTarget: false);
                        if (oTarget != null)
                        {
                            sExe = oTarget.FullName;
                        }
                    }
                    catch
                    {
                        // ignored
                    }

                    string sUser = string.Empty;
                    try
                    {
                        foreach (string sLine in await File.ReadAllLinesAsync(Path.Combine(sDirectory, "status"), oCancellationToken).ConfigureAwait(false))
                        {
                            if (sLine.StartsWith("Name:", StringComparison.Ordinal))
                            {
                                // Name 是内核短名，优先使用 stat 中的 comm。
                                if (string.IsNullOrWhiteSpace(sCommandLine))
                                {
                                    sCommandLine = sLine[5..].Trim();
                                }
                            }
                            else if (sLine.StartsWith("Uid:", StringComparison.Ordinal))
                            {
                                string[] arrUid = sLine[4..].Split('\t', StringSplitOptions.RemoveEmptyEntries);
                                if (arrUid.Length > 0 && uint.TryParse(arrUid[0], out uint uUid))
                                {
                                    dictUsers.TryGetValue(uUid, out string? sUserName);
                                    sUser = sUserName ?? uUid.ToString(CultureInfo.InvariantCulture);
                                }
                            }
                        }
                    }
                    catch
                    {
                        // ignored
                    }

                    string sKernelName = GetLinuxComm(sStat);
                    lstProcesses.Add(new ProcessInfo
                    {
                        Pid = iPid,
                        ParentPid = iParentPid,
                        Name = Trim(string.IsNullOrWhiteSpace(sKernelName) ? sCommandLine : sKernelName, 256),
                        ExecutablePath = Trim(sExe, 1024),
                        CommandLine = Trim(sCommandLine, 4000),
                        User = sUser,
                        CpuSeconds = dCpuSeconds,
                        MemoryBytes = uMemory,
                        State = sState
                    });
                }
                catch
                {
                    // 进程可能在枚举过程中退出。
                }
            }

            lstProcesses.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            return new ProcessListResponse
            {
                RefreshedAt = DateTimeOffset.Now,
                Total = lstProcesses.Count,
                Processes = lstProcesses
            };
        }
        catch (Exception oException)
        {
            oLogger.Warn($"读取 Linux 进程列表失败：{oException.Message}");
            return EmptyResponse("读取 Linux 进程列表失败");
        }
    }

    private void ApplyCpuPercent(ProcessListResponse oResponse)
    {
        DateTimeOffset tsNow = DateTimeOffset.UtcNow;
        Dictionary<int, CpuSample> dictNext = new();
        foreach (ProcessInfo oProcess in oResponse.Processes)
        {
            double dPercent = 0;
            if (dictCpuSamples.TryGetValue(oProcess.Pid, out CpuSample? oPrevious))
            {
                double dSeconds = (tsNow - oPrevious.At).TotalSeconds;
                double dDelta = oProcess.CpuSeconds - oPrevious.CpuSeconds;
                if (dSeconds > 0.2 && dDelta > 0)
                {
                    dPercent = Math.Clamp(dDelta / dSeconds / Math.Max(1, Environment.ProcessorCount) * 100.0d, 0, 100);
                }
            }

            oProcess.CpuPercent = Math.Round(dPercent, 1);
            dictNext[oProcess.Pid] = new CpuSample(oProcess.CpuSeconds, tsNow);
        }

        dictCpuSamples.Clear();
        foreach ((int iPid, CpuSample oSample) in dictNext)
        {
            dictCpuSamples[iPid] = oSample;
        }
    }

    private static Dictionary<uint, string> ReadLinuxUsers()
    {
        Dictionary<uint, string> dict = new();
        try
        {
            foreach (string sLine in File.ReadLines("/etc/passwd"))
            {
                string[] arr = sLine.Split(':');
                if (arr.Length >= 3 && uint.TryParse(arr[2], out uint uUid))
                {
                    dict[uUid] = arr[0];
                }
            }
        }
        catch
        {
            // ignored
        }

        return dict;
    }

    private static string GetLinuxComm(string sStat)
    {
        int iOpen = sStat.IndexOf('(');
        int iClose = sStat.LastIndexOf(')');
        return iOpen >= 0 && iClose > iOpen ? sStat[(iOpen + 1)..iClose] : string.Empty;
    }

    private static ProcessListResponse EmptyResponse(string sNote)
    {
        return new ProcessListResponse
        {
            RefreshedAt = DateTimeOffset.Now,
            Total = 0,
            Note = sNote,
            Processes = new List<ProcessInfo>()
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
        if (!oElement.TryGetProperty(sName, out JsonElement oValue))
        {
            return string.Empty;
        }

        return oValue.ValueKind == JsonValueKind.String ? oValue.GetString() ?? string.Empty : oValue.ToString();
    }

    private static int GetInt(JsonElement oElement, string sName)
    {
        return oElement.TryGetProperty(sName, out JsonElement oValue) && oValue.TryGetInt32(out int iValue) ? iValue : 0;
    }

    private static double GetDouble(JsonElement oElement, string sName)
    {
        return oElement.TryGetProperty(sName, out JsonElement oValue) && oValue.TryGetDouble(out double dValue) ? dValue : 0;
    }

    private static long ParseLong(string sValue)
    {
        return long.TryParse(sValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out long lValue) ? lValue : 0;
    }

    private static int ParseInt(string sValue)
    {
        return int.TryParse(sValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iValue) ? iValue : 0;
    }

    private static string Trim(string sValue, int iMax)
    {
        string sResult = (sValue ?? string.Empty).Trim();
        return sResult.Length <= iMax ? sResult : sResult[..iMax];
    }

    private sealed record CpuSample(double CpuSeconds, DateTimeOffset At);
}
