using System.Collections.Concurrent;
using System.Diagnostics;
using ServerDashboard.Logging;

namespace ServerDashboard.Disks;

public sealed class DiskUsageEntry
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public ulong SizeBytes { get; set; }
    public long ItemCount { get; set; }
    public string Error { get; set; } = string.Empty;
}

public sealed class DiskUsageSnapshot
{
    public string Path { get; set; } = string.Empty;
    public string Root { get; set; } = string.Empty;
    public string Status { get; set; } = "scanning";
    public DateTimeOffset? ScannedAt { get; set; }
    public ulong TotalBytes { get; set; }
    public string? Note { get; set; }
    public List<DiskUsageEntry> Entries { get; set; } = new();
}

/// <summary>
/// 目录占用分析：后台异步扫描，按路径缓存 1 小时；首次请求返回 scanning，前端轮询。
/// </summary>
public sealed class DiskUsageService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(1);
    private readonly DiskService oDiskService;
    private readonly AppLogger oLogger;
    private readonly ConcurrentDictionary<string, CacheItem> dictCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> dictScans = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim oScanGate = new(2, 2);

    public DiskUsageService(DiskService oDiskService, AppLogger oLogger)
    {
        this.oDiskService = oDiskService;
        this.oLogger = oLogger;
    }

    public async Task<DiskUsageSnapshot> GetAsync(string sPath, bool bForceRefresh = false, CancellationToken oCancellationToken = default)
    {
        string sRequested = (sPath ?? string.Empty).Trim();
        if (sRequested.Length == 0 || sRequested.Contains('\0'))
        {
            return ErrorSnapshot(sRequested, "目录路径不合法");
        }

        string sFullPath;
        try
        {
            sFullPath = Path.GetFullPath(sRequested);
        }
        catch
        {
            return ErrorSnapshot(sRequested, "目录路径不合法");
        }

        DiskSnapshot oDisks = await oDiskService.GetSnapshotAsync(false, oCancellationToken).ConfigureAwait(false);
        MountedVolume? oVolume = FindVolume(oDisks, sFullPath);
        if (oVolume == null)
        {
            return ErrorSnapshot(sFullPath, "目录不属于当前已挂载的卷");
        }

        string sRoot = NormalizeDirectory(oVolume.MountPoint);
        string sKey = NormalizeDirectory(sFullPath);
        if (dictCache.TryGetValue(sKey, out CacheItem? oCached))
        {
            if (!bForceRefresh && DateTimeOffset.UtcNow - oCached.ScannedAt < CacheTtl)
            {
                return CloneReady(oCached.Snapshot);
            }

            if (dictScans.ContainsKey(sKey))
            {
                return CloneScanning(oCached.Snapshot, sRoot, sKey);
            }
        }
        else if (dictScans.ContainsKey(sKey))
        {
            return new DiskUsageSnapshot
            {
                Path = sKey,
                Root = sRoot,
                Status = "scanning",
                Note = "正在后台扫描目录，请稍候…",
                Entries = new List<DiskUsageEntry>()
            };
        }

        DiskUsageSnapshot oScanning = CloneScanning(
            oCached?.Snapshot,
            sRoot,
            sKey);
        StartScan(sKey, sRoot);
        return oScanning;
    }

    public Task EnsureScanAsync(string sPath)
    {
        string sFullPath;
        try
        {
            sFullPath = NormalizeDirectory(Path.GetFullPath((sPath ?? string.Empty).Trim()));
        }
        catch
        {
            return Task.CompletedTask;
        }

        if (dictCache.TryGetValue(sFullPath, out CacheItem? oCached) &&
            DateTimeOffset.UtcNow - oCached.ScannedAt < CacheTtl)
        {
            return Task.CompletedTask;
        }

        StartScan(sFullPath, sFullPath);
        return Task.CompletedTask;
    }

    private void StartScan(string sKey, string sRoot)
    {
        dictScans.GetOrAdd(sKey, sIgnoredKey => Task.Run(async () =>
        {
            await oScanGate.WaitAsync().ConfigureAwait(false);
            try
            {
                DiskUsageSnapshot oSnapshot = await ScanAsync(sKey, sRoot).ConfigureAwait(false);
                dictCache[sKey] = new CacheItem(oSnapshot, DateTimeOffset.UtcNow);
            }
            finally
            {
                oScanGate.Release();
                dictScans.TryRemove(sKey, out _);
            }
        }));
    }

    private async Task<DiskUsageSnapshot> ScanAsync(string sPath, string sRoot)
    {
        await Task.Yield();
        DiskUsageSnapshot oSnapshot = new()
        {
            Path = sPath,
            Root = sRoot,
            Status = "ready",
            ScannedAt = DateTimeOffset.Now
        };

        Stopwatch oStopwatch = Stopwatch.StartNew();
        try
        {
            if (!Directory.Exists(sPath))
            {
                oSnapshot.Status = "error";
                oSnapshot.Note = "目录不存在或不可访问";
                return oSnapshot;
            }

            List<DiskUsageEntry> lstEntries = new();
            EnumerationOptions oOptions = new()
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                ReturnSpecialDirectories = false,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            foreach (string sEntry in Directory.EnumerateFileSystemEntries(sPath))
            {
                if (lstEntries.Count >= 1000)
                {
                    break;
                }

                DiskUsageEntry oEntry = new()
                {
                    Name = Path.GetFileName(sEntry),
                    FullPath = sEntry
                };

                if (ShouldSkipEntry(sPath, sEntry))
                {
                    continue;
                }

                try
                {
                    FileAttributes oAttributes = File.GetAttributes(sEntry);
                    if ((oAttributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    if ((oAttributes & FileAttributes.Directory) != 0)
                    {
                        oEntry.IsDirectory = true;
                        ulong uSize = 0;
                        long lCount = 0;
                        foreach (string sFile in Directory.EnumerateFiles(sEntry, "*", oOptions))
                        {
                            try
                            {
                                uSize += (ulong)Math.Max(0, new FileInfo(sFile).Length);
                                lCount++;
                            }
                            catch
                            {
                                // ignored
                            }
                        }

                        oEntry.SizeBytes = uSize;
                        oEntry.ItemCount = lCount;
                    }
                    else
                    {
                        FileInfo oInfo = new(sEntry);
                        oEntry.SizeBytes = (ulong)Math.Max(0, oInfo.Length);
                        oEntry.ItemCount = 1;
                    }
                }
                catch (Exception oException)
                {
                    oEntry.Error = oException.Message;
                }

                lstEntries.Add(oEntry);
                oSnapshot.TotalBytes += oEntry.SizeBytes;
            }

            oSnapshot.Entries = lstEntries
                .OrderByDescending(o => o.SizeBytes)
                .ThenBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            oSnapshot.Note = $"扫描耗时 {oStopwatch.ElapsedMilliseconds} ms";
        }
        catch (Exception oException)
        {
            oLogger.Warn($"扫描目录占用 {sPath} 失败：{oException.Message}");
            oSnapshot.Status = "error";
            oSnapshot.Note = oException.Message;
        }

        return oSnapshot;
    }

    private static bool ShouldSkipEntry(string sParentPath, string sEntry)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        string sNormalizedParent = NormalizeDirectory(sParentPath);
        if (sNormalizedParent != "/")
        {
            return false;
        }

        string sName = Path.GetFileName(sEntry);
        return sName is "proc" or "sys" or "dev" or "run";
    }

    private static MountedVolume? FindVolume(DiskSnapshot oDisks, string sPath)    {
        return oDisks.Volumes
            .Where(o => !string.IsNullOrWhiteSpace(o.MountPoint))
            .OrderByDescending(o => o.MountPoint.Length)
            .FirstOrDefault(o =>
            {
                string sRoot = NormalizeDirectory(o.MountPoint);
                return string.Equals(NormalizeDirectory(sPath), sRoot, StringComparison.OrdinalIgnoreCase) ||
                       NormalizeDirectory(sPath).StartsWith(
                           sRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar,
                           StringComparison.OrdinalIgnoreCase);
            });
    }

    private static string NormalizeDirectory(string sPath)
    {
        string sFull = Path.GetFullPath(sPath);
        if (sFull.Length > Path.GetPathRoot(sFull)?.Length)
        {
            sFull = sFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return sFull;
    }

    private static DiskUsageSnapshot CloneReady(DiskUsageSnapshot oSource)
    {
        return new DiskUsageSnapshot
        {
            Path = oSource.Path,
            Root = oSource.Root,
            Status = oSource.Status,
            ScannedAt = oSource.ScannedAt,
            TotalBytes = oSource.TotalBytes,
            Note = oSource.Note,
            Entries = oSource.Entries.Select(CloneEntry).ToList()
        };
    }

    private static DiskUsageSnapshot CloneScanning(DiskUsageSnapshot? oCached, string sRoot, string sPath)
    {
        return new DiskUsageSnapshot
        {
            Path = sPath,
            Root = sRoot,
            Status = "scanning",
            ScannedAt = oCached?.ScannedAt,
            TotalBytes = oCached?.TotalBytes ?? 0,
            Note = oCached == null ? "正在后台扫描目录，请稍候…" : "正在后台刷新，先显示上次结果…",
            Entries = oCached?.Entries.Select(CloneEntry).ToList() ?? new List<DiskUsageEntry>()
        };
    }

    private static DiskUsageEntry CloneEntry(DiskUsageEntry oEntry)
    {
        return new DiskUsageEntry
        {
            Name = oEntry.Name,
            FullPath = oEntry.FullPath,
            IsDirectory = oEntry.IsDirectory,
            SizeBytes = oEntry.SizeBytes,
            ItemCount = oEntry.ItemCount,
            Error = oEntry.Error
        };
    }

    private static DiskUsageSnapshot ErrorSnapshot(string sPath, string sNote)
    {
        return new DiskUsageSnapshot
        {
            Path = sPath,
            Status = "error",
            Note = sNote,
            Entries = new List<DiskUsageEntry>()
        };
    }

    private sealed record CacheItem(DiskUsageSnapshot Snapshot, DateTimeOffset ScannedAt);
}
