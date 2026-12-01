using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerDashboard.Logging;
using ServerDashboard.Web;

namespace ServerDashboard.Monitoring;

public sealed class FileMonitorDefinition
{
    public string Id { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Keyword { get; set; } = string.Empty;
    public bool Wildcard { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class FileMonitorStore
{
    public int Version { get; set; } = 1;
    public List<FileMonitorDefinition> Monitors { get; set; } = new();
}

public sealed class FileMonitorStatus
{
    public string Id { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Keyword { get; set; } = string.Empty;
    public bool Wildcard { get; set; }
    public long Hits { get; set; }
    public long Lines { get; set; }
    public bool Exists { get; set; }
    public bool Truncated { get; set; }
    public long FileSizeBytes { get; set; }
    public string Error { get; set; } = string.Empty;
    public DateTimeOffset? ScannedAt { get; set; }
}

public sealed class FileMonitorListResponse
{
    public DateTimeOffset RefreshedAt { get; set; }
    public int MonitorCount { get; set; }
    public long TotalHits { get; set; }
    public int ErrorCount { get; set; }
    public List<FileMonitorStatus> Monitors { get; set; } = new();
}

public sealed class FileMonitorHit
{
    public long LineNumber { get; set; }
    public string Text { get; set; } = string.Empty;
}

public sealed class FileMonitorDetailResponse
{
    public string Id { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Keyword { get; set; } = string.Empty;
    public long Hits { get; set; }
    public bool Truncated { get; set; }
    public string Error { get; set; } = string.Empty;
    public DateTimeOffset? ScannedAt { get; set; }
    public List<FileMonitorHit> HitLines { get; set; } = new();
}

public sealed class FileMonitorRequest
{
    public string Path { get; set; } = string.Empty;
    public string Keyword { get; set; } = string.Empty;
    public bool? Wildcard { get; set; }
}

/// <summary>
/// 文件关键词监控：定义持久化到 Data/file-monitors.json，按需扫描并缓存结果。
/// 文本关键字为不区分大小写的包含匹配；通配符模式支持 * 与 ?。
/// </summary>
public sealed class FileMonitorService
{
    private const int MaxHitLines = 500;
    private const int MaxLineLength = 1000;
    private const long MaxScanBytes = 50L * 1024 * 1024;
    private static readonly TimeSpan ResultTtl = TimeSpan.FromSeconds(10);

    private readonly AppLogger oLogger;
    private readonly object oLock = new();
    private readonly Dictionary<string, FileMonitorDefinition> dictMonitors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ScanResult> dictResults = new(StringComparer.OrdinalIgnoreCase);
    private readonly string sStorePath;

    public FileMonitorService(AppLogger oLogger)
    {
        this.oLogger = oLogger;
        sStorePath = System.IO.Path.Combine(AppPaths.DataDirectory, "file-monitors.json");
        LoadStore();
    }

    public async Task<FileMonitorListResponse> GetListAsync(bool bForceRefresh = false, CancellationToken oCancellationToken = default)
    {
        List<FileMonitorDefinition> lstDefinitions;
        lock (oLock)
        {
            lstDefinitions = dictMonitors.Values
                .OrderBy(o => o.CreatedAt)
                .ToList();
        }

        List<Task<FileMonitorStatus>> lstTasks = new();
        using SemaphoreSlim oGate = new(4, 4);
        foreach (FileMonitorDefinition oDefinition in lstDefinitions)
        {
            lstTasks.Add(ScanStatusAsync(oDefinition, bForceRefresh, oCancellationToken, oGate));
        }

        FileMonitorStatus[] arrStatuses = await Task.WhenAll(lstTasks).ConfigureAwait(false);
        return new FileMonitorListResponse
        {
            RefreshedAt = DateTimeOffset.Now,
            MonitorCount = arrStatuses.Length,
            TotalHits = arrStatuses.Sum(o => o.Hits),
            ErrorCount = arrStatuses.Count(o => !string.IsNullOrWhiteSpace(o.Error)),
            Monitors = arrStatuses.ToList()
        };
    }

    public async Task<FileMonitorDetailResponse> GetDetailAsync(string sId, bool bForceRefresh = false, CancellationToken oCancellationToken = default)
    {
        FileMonitorDefinition? oDefinition;
        lock (oLock)
        {
            dictMonitors.TryGetValue(sId, out oDefinition);
        }

        if (oDefinition == null)
        {
            return new FileMonitorDetailResponse { Id = sId, Error = "监控对象不存在" };
        }

        ScanResult oResult = await ScanAsync(oDefinition, bForceRefresh, oCancellationToken).ConfigureAwait(false);
        return new FileMonitorDetailResponse
        {
            Id = oDefinition.Id,
            Path = oDefinition.Path,
            Keyword = oDefinition.Keyword,
            Hits = oResult.Hits,
            Truncated = oResult.Truncated,
            Error = oResult.Error,
            ScannedAt = oResult.ScannedAt,
            HitLines = oResult.HitLines
        };
    }

    public async Task<(bool Success, string Message, string? Id)> AddAsync(
        FileMonitorRequest oRequest,
        CancellationToken oCancellationToken = default)
    {
        string sPath = (oRequest.Path ?? string.Empty).Trim();
        string sKeyword = (oRequest.Keyword ?? string.Empty).Trim();
        if (sPath.Length == 0 || sPath.Length > 1024 || sPath.Contains('\0'))
        {
            return (false, "文件路径不合法", null);
        }

        if (sKeyword.Length == 0 || sKeyword.Length > 256 || sKeyword.Contains('\0'))
        {
            return (false, "关键字不能为空且不能超过 256 个字符", null);
        }

        string sFullPath;
        try
        {
            sFullPath = System.IO.Path.IsPathRooted(sPath)
                ? System.IO.Path.GetFullPath(sPath)
                : System.IO.Path.GetFullPath(System.IO.Path.Combine(AppPaths.BaseDirectory, sPath));
        }
        catch
        {
            return (false, "文件路径不合法", null);
        }

        bool bWildcard = oRequest.Wildcard ?? (sKeyword.Contains('*') || sKeyword.Contains('?'));
        FileMonitorDefinition oDefinition = new()
        {
            Id = Guid.NewGuid().ToString("N"),
            Path = sFullPath,
            Keyword = sKeyword,
            Wildcard = bWildcard,
            CreatedAt = DateTimeOffset.Now
        };

        lock (oLock)
        {
            if (dictMonitors.Values.Any(o =>
                    string.Equals(o.Path, sFullPath, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(o.Keyword, sKeyword, StringComparison.Ordinal) &&
                    o.Wildcard == bWildcard))
            {
                return (false, "相同的监控对象已存在", null);
            }

            dictMonitors[oDefinition.Id] = oDefinition;
        }

        await SaveStoreAsync(oCancellationToken).ConfigureAwait(false);
        oLogger.Info($"新增文件监控：{sFullPath} / {sKeyword}");
        return (true, "已添加监控对象", oDefinition.Id);
    }

    public async Task<bool> DeleteAsync(string sId, CancellationToken oCancellationToken = default)
    {
        bool bRemoved;
        lock (oLock)
        {
            bRemoved = dictMonitors.Remove(sId);
            dictResults.Remove(sId);
        }

        if (!bRemoved)
        {
            return false;
        }

        await SaveStoreAsync(oCancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<FileMonitorStatus> ScanStatusAsync(
        FileMonitorDefinition oDefinition,
        bool bForceRefresh,
        CancellationToken oCancellationToken,
        SemaphoreSlim oGate)
    {
        await oGate.WaitAsync(oCancellationToken).ConfigureAwait(false);
        try
        {
            ScanResult oResult = await ScanAsync(oDefinition, bForceRefresh, oCancellationToken).ConfigureAwait(false);
            return new FileMonitorStatus
            {
                Id = oDefinition.Id,
                Path = oDefinition.Path,
                Keyword = oDefinition.Keyword,
                Wildcard = oDefinition.Wildcard,
                Hits = oResult.Hits,
                Lines = oResult.Lines,
                Exists = oResult.Exists,
                Truncated = oResult.Truncated,
                FileSizeBytes = oResult.FileSizeBytes,
                Error = oResult.Error,
                ScannedAt = oResult.ScannedAt
            };
        }
        finally
        {
            oGate.Release();
        }
    }

    private async Task<ScanResult> ScanAsync(
        FileMonitorDefinition oDefinition,
        bool bForceRefresh,
        CancellationToken oCancellationToken)
    {
        lock (oLock)
        {
            if (!bForceRefresh &&
                dictResults.TryGetValue(oDefinition.Id, out ScanResult? oCached) &&
                DateTimeOffset.UtcNow - oCached.ScannedAt < ResultTtl)
            {
                return oCached;
            }
        }

        ScanResult oResult = new() { ScannedAt = DateTimeOffset.Now };
        Regex? oRegex = null;
        if (oDefinition.Wildcard)
        {
            string sPattern = "^" + Regex.Escape(oDefinition.Keyword)
                .Replace("\\*", ".*", StringComparison.Ordinal)
                .Replace("\\?", ".", StringComparison.Ordinal) + "$";
            try
            {
                oRegex = new Regex(sPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            }
            catch (Exception oException)
            {
                oResult.Error = $"通配符表达式无效：{oException.Message}";
                return oResult;
            }
        }

        try
        {
            FileInfo oInfo = new(oDefinition.Path);
            oResult.Exists = oInfo.Exists;
            if (!oInfo.Exists)
            {
                oResult.Error = "文件不存在";
                return oResult;
            }

            oResult.FileSizeBytes = oInfo.Length;
            if (oInfo.Length > MaxScanBytes)
            {
                oResult.Truncated = true;
            }

            using CancellationTokenSource oCts = CancellationTokenSource.CreateLinkedTokenSource(oCancellationToken);
            oCts.CancelAfter(TimeSpan.FromSeconds(15));
            using FileStream oStream = new(oDefinition.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using StreamReader oReader = new(oStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            long lLineNumber = 0;
            while (!oReader.EndOfStream && lLineNumber < 500_000)
            {
                oCts.Token.ThrowIfCancellationRequested();
                string? sLine = await oReader.ReadLineAsync(oCts.Token).ConfigureAwait(false);
                if (sLine == null)
                {
                    break;
                }

                lLineNumber++;
                bool bMatch = oRegex != null
                    ? oRegex.IsMatch(sLine)
                    : sLine.Contains(oDefinition.Keyword, StringComparison.OrdinalIgnoreCase);
                if (!bMatch)
                {
                    continue;
                }

                oResult.Hits++;
                if (oResult.HitLines.Count < MaxHitLines)
                {
                    oResult.HitLines.Add(new FileMonitorHit
                    {
                        LineNumber = lLineNumber,
                        Text = sLine.Length <= MaxLineLength ? sLine : sLine[..MaxLineLength]
                    });
                }
            }

            oResult.Lines = lLineNumber;
            if (oReader.EndOfStream == false)
            {
                oResult.Truncated = true;
            }
        }
        catch (OperationCanceledException)
        {
            oResult.Error = "扫描超时";
        }
        catch (Exception oException)
        {
            oResult.Error = oException.Message;
        }

        lock (oLock)
        {
            dictResults[oDefinition.Id] = oResult;
        }

        return oResult;
    }

    private void LoadStore()
    {
        try
        {
            if (!File.Exists(sStorePath))
            {
                return;
            }

            string sJson = File.ReadAllText(sStorePath, Encoding.UTF8);
            FileMonitorStore? oStore = JsonSerializer.Deserialize(sJson, DashboardJsonContext.Default.FileMonitorStore);
            if (oStore?.Monitors == null)
            {
                return;
            }

            foreach (FileMonitorDefinition? oMonitor in oStore.Monitors.Take(500))
            {
                if (oMonitor == null || string.IsNullOrWhiteSpace(oMonitor.Id) || string.IsNullOrWhiteSpace(oMonitor.Path))
                {
                    continue;
                }

                dictMonitors[oMonitor.Id] = oMonitor;
            }
        }
        catch (Exception oException)
        {
            oLogger.Warn($"读取文件监控配置失败：{oException.Message}");
        }
    }

    private async Task SaveStoreAsync(CancellationToken oCancellationToken)
    {
        FileMonitorStore oStore;
        lock (oLock)
        {
            oStore = new FileMonitorStore
            {
                Version = 1,
                Monitors = dictMonitors.Values
                    .OrderBy(o => o.CreatedAt)
                    .ToList()
            };
        }

        try
        {
            string sTemp = sStorePath + ".tmp";
            string sJson = JsonSerializer.Serialize(oStore, DashboardJsonContext.Default.FileMonitorStore);
            await File.WriteAllTextAsync(sTemp, sJson, Encoding.UTF8, oCancellationToken).ConfigureAwait(false);
            File.Move(sTemp, sStorePath, overwrite: true);
        }
        catch (Exception oException)
        {
            oLogger.Error("保存文件监控配置失败", oException);
        }
    }

    private sealed class ScanResult
    {
        public long Hits { get; set; }
        public long Lines { get; set; }
        public bool Exists { get; set; }
        public bool Truncated { get; set; }
        public long FileSizeBytes { get; set; }
        public string Error { get; set; } = string.Empty;
        public DateTimeOffset ScannedAt { get; set; }
        public List<FileMonitorHit> HitLines { get; } = new();
    }
}
