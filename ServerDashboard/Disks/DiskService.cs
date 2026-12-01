using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ServerDashboard.Logging;
using ServerDashboard.Security;

namespace ServerDashboard.Disks;

/// <summary>磁盘信息采集门面：异步采集、超时保护、缓存与 stale-while-revalidate。</summary>
public sealed class DiskService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SnapshotTimeout = TimeSpan.FromSeconds(4);

    private readonly AppLogger oLogger;
    private readonly object oStateLock = new();
    private DiskSnapshot? oCachedSnapshot;
    private DateTimeOffset tsCachedAt = DateTimeOffset.MinValue;
    private Task<DiskSnapshot>? oRefreshTask;
    private int iCacheGeneration;

    private readonly Dictionary<string, CachedUsage> dictUsageCache = new(StringComparer.OrdinalIgnoreCase);

    public DiskService(AppLogger oLogger)
    {
        this.oLogger = oLogger;
    }

    /// <summary>
    /// 获取磁盘快照。普通轮询命中缓存立即返回；缓存过期时返回旧快照并在后台刷新。
    /// 强制刷新或首次加载时会等待一次有超时上限的采集。
    /// </summary>
    public async Task<DiskSnapshot> GetSnapshotAsync(bool bForceRefresh = false, CancellationToken oCancellationToken = default)
    {
        DiskSnapshot? oCached;
        bool bFresh;
        lock (oStateLock)
        {
            oCached = oCachedSnapshot;
            bFresh = oCached != null && DateTimeOffset.UtcNow - tsCachedAt < CacheTtl;
        }

        if (!bForceRefresh && bFresh)
        {
            return oCached!;
        }

        Task<DiskSnapshot> oRefresh;
        lock (oStateLock)
        {
            if (oRefreshTask == null || oRefreshTask.IsCompleted)
            {
                int iGeneration = iCacheGeneration;
                oRefreshTask = RefreshAsync(iGeneration);
            }

            oRefresh = oRefreshTask;
        }

        if (!bForceRefresh && oCached != null)
        {
            return oCached;
        }

        return await oRefresh.WaitAsync(oCancellationToken).ConfigureAwait(false);
    }

    public void Invalidate()
    {
        lock (oStateLock)
        {
            iCacheGeneration++;
            oCachedSnapshot = null;
            tsCachedAt = DateTimeOffset.MinValue;
            oRefreshTask = null;
        }
    }

    private async Task<DiskSnapshot> RefreshAsync(int iGeneration)
    {
        try
        {
            using CancellationTokenSource oCts = new(SnapshotTimeout);
            Stopwatch oStopwatch = Stopwatch.StartNew();
            DiskSnapshot oSnapshot = OperatingSystem.IsLinux()
                ? await BuildLinuxSnapshotAsync(oCts.Token).ConfigureAwait(false)
                : await Task.Run(BuildWindowsSnapshot, oCts.Token).WaitAsync(oCts.Token).ConfigureAwait(false);
            oStopwatch.Stop();

            if (oStopwatch.ElapsedMilliseconds >= 1000)
            {
                oLogger.Warn($"磁盘枚举耗时 {oStopwatch.ElapsedMilliseconds} ms");
            }

            ApplyPreviousVolumesIfEmpty(oSnapshot);
            ApplyCachedUsage(oSnapshot);

            lock (oStateLock)
            {
                if (iGeneration == iCacheGeneration)
                {
                    oCachedSnapshot = oSnapshot;
                    tsCachedAt = DateTimeOffset.UtcNow;
                }
            }

            return oSnapshot;
        }
        catch (OperationCanceledException)
        {
            oLogger.Warn("磁盘枚举超时，返回缓存或空快照");
            return GetFallbackSnapshot(iGeneration, "磁盘枚举超时（lsblk / 容量读取未在限定时间内完成）。");
        }
        catch (Exception oException)
        {
            oLogger.Error("枚举磁盘信息失败", oException);
            return GetFallbackSnapshot(iGeneration, "枚举磁盘信息失败，请查看运行日志。");
        }
        finally
        {
            lock (oStateLock)
            {
                if (iGeneration == iCacheGeneration)
                {
                    oRefreshTask = null;
                }
            }
        }
    }

    private void ApplyPreviousVolumesIfEmpty(DiskSnapshot oSnapshot)
    {
        bool bReused = false;
        lock (oStateLock)
        {
            if (oSnapshot.Volumes.Count == 0 &&
                oCachedSnapshot != null &&
                oCachedSnapshot.Volumes.Count > 0)
            {
                oSnapshot.Volumes = oCachedSnapshot.Volumes.Select(CloneVolume).ToList();
                bReused = true;
            }
        }

        if (bReused)
        {
            oSnapshot.Note = string.IsNullOrWhiteSpace(oSnapshot.Note)
                ? "本次枚举未返回卷列表，显示上一次成功结果。"
                : oSnapshot.Note + " 本次枚举未返回卷列表，显示上一次成功结果。";
        }
    }

    private static MountedVolume CloneVolume(MountedVolume oVolume)
    {
        return new MountedVolume
        {
            Name = oVolume.Name,
            MountPoint = oVolume.MountPoint,
            Device = oVolume.Device,
            Model = oVolume.Model,
            Label = oVolume.Label,
            FsType = oVolume.FsType,
            DriveType = oVolume.DriveType,
            TotalBytes = oVolume.TotalBytes,
            FreeBytes = oVolume.FreeBytes,
            UsedBytes = oVolume.UsedBytes,
            UsagePercent = oVolume.UsagePercent,
            IsRemovable = oVolume.IsRemovable
        };
    }

    private void ApplyCachedUsage(DiskSnapshot oSnapshot)
    {
        bool bMerged = false;
        lock (oStateLock)
        {
            foreach (MountedVolume oVolume in oSnapshot.Volumes)
            {
                string sKey = string.IsNullOrWhiteSpace(oVolume.MountPoint) ? oVolume.Device : oVolume.MountPoint;
                if (string.IsNullOrWhiteSpace(sKey))
                {
                    continue;
                }

                if (oVolume.TotalBytes == 0 && dictUsageCache.TryGetValue(sKey, out CachedUsage? oCached))
                {
                    oVolume.TotalBytes = oCached.TotalBytes;
                    oVolume.FreeBytes = oCached.FreeBytes;
                    oVolume.UsedBytes = oCached.UsedBytes;
                    oVolume.UsagePercent = oCached.UsagePercent;
                    bMerged = true;
                }
                else if (oVolume.TotalBytes > 0)
                {
                    dictUsageCache[sKey] = new CachedUsage(
                        oVolume.TotalBytes,
                        oVolume.FreeBytes,
                        oVolume.UsedBytes,
                        oVolume.UsagePercent);
                }
            }
        }

        if (bMerged)
        {
            oSnapshot.Note = string.IsNullOrWhiteSpace(oSnapshot.Note)
                ? "部分卷的容量沿用上一次成功枚举结果。"
                : oSnapshot.Note + " 部分卷的容量沿用上一次成功枚举结果。";
        }
    }

    private sealed record CachedUsage(
        ulong TotalBytes,
        ulong FreeBytes,
        ulong UsedBytes,
        double UsagePercent);

    private DiskSnapshot GetFallbackSnapshot(int iGeneration, string sNote)
    {
        lock (oStateLock)
        {
            if (oCachedSnapshot != null)
            {
                return oCachedSnapshot;
            }

            DiskSnapshot oSnapshot = new()
            {
                RefreshedAt = DateTimeOffset.Now,
                IsLinux = OperatingSystem.IsLinux(),
                IsElevated = PrivilegeCheck.IsElevated(),
                IsSupported = false,
                Note = sNote,
                Volumes = new List<MountedVolume>(),
                UnmountedDevices = new List<UnmountedDevice>()
            };

            if (iGeneration == iCacheGeneration)
            {
                oCachedSnapshot = oSnapshot;
                tsCachedAt = DateTimeOffset.UtcNow;
            }

            return oSnapshot;
        }
    }

    private DiskSnapshot BuildWindowsSnapshot()
    {
        List<MountedVolume> lstVolumes = new();
        foreach (DriveInfo oDrive in DriveInfo.GetDrives())
        {
            try
            {
                if (!oDrive.IsReady)
                {
                    continue;
                }

                if (oDrive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Network))
                {
                    continue;
                }

                string sDriveRoot = oDrive.Name;
                ulong uTotal = SafeULong(() => (ulong)oDrive.TotalSize);
                ulong uFree = SafeULong(() => (ulong)oDrive.TotalFreeSpace);
                ulong uUsed = uTotal >= uFree ? uTotal - uFree : 0;
                string sLabel = SafeString(() => oDrive.VolumeLabel);
                string sFsType = SafeString(() => oDrive.DriveFormat);
                string sModel = oDrive.DriveType == DriveType.Network
                    ? "网络驱动器"
                    : WindowsDiskInfo.TryReadModel(sDriveRoot);

                if (string.IsNullOrWhiteSpace(sModel))
                {
                    sModel = oDrive.DriveType == DriveType.Removable ? "可移动磁盘" : "本地磁盘";
                }

                lstVolumes.Add(new MountedVolume
                {
                    Name = sDriveRoot.TrimEnd('\\'),
                    MountPoint = sDriveRoot,
                    Device = sDriveRoot.TrimEnd('\\'),
                    Model = sModel,
                    Label = sLabel,
                    FsType = string.IsNullOrWhiteSpace(sFsType) ? "未知" : sFsType,
                    DriveType = oDrive.DriveType.ToString(),
                    TotalBytes = uTotal,
                    FreeBytes = uFree,
                    UsedBytes = uUsed,
                    UsagePercent = uTotal == 0 ? 0 : Math.Clamp((double)uUsed / uTotal * 100.0d, 0, 100),
                    IsRemovable = oDrive.DriveType == DriveType.Removable
                });
            }
            catch
            {
                // 单个卷不可访问时跳过。
            }
        }

        lstVolumes.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return new DiskSnapshot
        {
            RefreshedAt = DateTimeOffset.Now,
            IsLinux = false,
            IsElevated = PrivilegeCheck.IsElevated(),
            IsSupported = true,
            Note = "Windows 下显示已挂载的驱动器；未挂载设备管理仅适用于 Linux。",
            Volumes = lstVolumes,
            UnmountedDevices = new List<UnmountedDevice>()
        };
    }

    private async Task<DiskSnapshot> BuildLinuxSnapshotAsync(CancellationToken oCancellationToken)
    {
        List<MountedVolume> lstVolumes = new();
        List<UnmountedDevice> lstUnmounted = new();
        List<string> lstNotes = new();

        Task<LinuxDiskInfo.LsblkResult> oLsblkTask = LinuxDiskInfo.ReadLsblkAsync(oLogger, oCancellationToken);
        Task<LinuxDiskInfo.UsageResult> oUsageTask = LinuxDiskInfo.ReadUsageAsync(oLogger, oCancellationToken);

        LinuxDiskInfo.LsblkResult oLsblk;
        LinuxDiskInfo.UsageResult oUsage;
        try
        {
            oLsblk = await oLsblkTask.ConfigureAwait(false);
        }
        catch (Exception oException)
        {
            oLogger.Warn($"lsblk 采集失败：{oException.Message}");
            oLsblk = new LinuxDiskInfo.LsblkResult();
        }

        try
        {
            oUsage = await oUsageTask.ConfigureAwait(false);
        }
        catch (Exception oException)
        {
            oLogger.Warn($"文件系统容量采集失败：{oException.Message}");
            oUsage = new LinuxDiskInfo.UsageResult();
        }

        if (!oLsblk.Success)
        {
            lstNotes.Add("未获取到 lsblk 输出（请确认已安装 util-linux，或磁盘枚举超时）；磁盘型号与未挂载设备列表可能不完整。");
        }

        if (!oUsage.Success)
        {
            lstNotes.Add("文件系统容量读取超时或不可用，容量可能显示为 0。");
        }

        Dictionary<string, LinuxDiskInfo.LsblkNode> dictMountSourceNodes = new(StringComparer.OrdinalIgnoreCase);
        foreach (LinuxDiskInfo.LsblkNode oNode in oLsblk.AllNodes)
        {
            dictMountSourceNodes[oNode.Name] = oNode;
            dictMountSourceNodes[oNode.KName] = oNode;
        }

        HashSet<string> setMountedNames = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> setMountTargets = new(StringComparer.OrdinalIgnoreCase);

        foreach (LinuxDiskInfo.MountEntry oMount in LinuxDiskInfo.ReadMounts())
        {
            try
            {
                string sDevice = oMount.Source;
                if (!sDevice.StartsWith("/dev/", StringComparison.Ordinal) ||
                    sDevice.Contains("/loop", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!setMountTargets.Add(oMount.Target))
                {
                    continue;
                }

                string sBaseName = LinuxDiskInfo.GetDeviceBaseName(sDevice);
                setMountedNames.Add(sBaseName);
                if (dictMountSourceNodes.TryGetValue(sBaseName, out LinuxDiskInfo.LsblkNode? oNode))
                {
                    setMountedNames.Add(oNode.Name);
                    setMountedNames.Add(oNode.KName);
                }

                string sModel = oNode != null ? oNode.GetModel() : string.Empty;
                string sLabel = oNode?.Label ?? string.Empty;

                ulong uTotal = 0;
                ulong uFree = 0;
                if (oUsage.Usage.TryGetValue(oMount.Target, out LinuxDiskInfo.UsageInfo? oUsageInfo))
                {
                    uTotal = oUsageInfo.TotalBytes;
                    uFree = oUsageInfo.FreeBytes;
                }

                ulong uUsed = uTotal >= uFree ? uTotal - uFree : 0;
                lstVolumes.Add(new MountedVolume
                {
                    Name = oMount.Target,
                    MountPoint = oMount.Target,
                    Device = sDevice,
                    Model = string.IsNullOrWhiteSpace(sModel) ? "未知型号" : sModel,
                    Label = sLabel,
                    FsType = oMount.FsType,
                    DriveType = "Linux",
                    TotalBytes = uTotal,
                    FreeBytes = uFree,
                    UsedBytes = uUsed,
                    UsagePercent = uTotal == 0 ? 0 : Math.Clamp((double)uUsed / uTotal * 100.0d, 0, 100),
                    IsRemovable = sDevice.Contains("/usb", StringComparison.OrdinalIgnoreCase)
                });
            }
            catch (Exception oException)
            {
                oLogger.Warn($"读取 Linux 挂载点 {oMount.Target} 失败：{oException.Message}");
            }
        }

        lstVolumes.Sort((a, b) => string.Compare(a.MountPoint, b.MountPoint, StringComparison.Ordinal));

        if (oLsblk.Success)
        {
            foreach (LinuxDiskInfo.LsblkNode oNode in oLsblk.AllNodes)
            {
                if (!LinuxDiskInfo.IsMountableLeaf(oNode) || oNode.IsMounted)
                {
                    continue;
                }

                if (setMountedNames.Contains(oNode.Name) || setMountedNames.Contains(oNode.KName))
                {
                    continue;
                }

                string sDevice = LinuxDiskInfo.GetDevicePath(oNode);
                if (string.IsNullOrWhiteSpace(sDevice) ||
                    lstUnmounted.Any(o => string.Equals(o.Device, sDevice, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                lstUnmounted.Add(new UnmountedDevice
                {
                    Device = sDevice,
                    Name = oNode.Name,
                    FsType = oNode.FsType,
                    Model = oNode.GetModel(),
                    Type = oNode.Type,
                    Transport = oNode.Transport,
                    SizeBytes = oNode.SizeBytes
                });
            }
        }

        lstUnmounted.Sort((a, b) => string.Compare(a.Device, b.Device, StringComparison.OrdinalIgnoreCase));

        return new DiskSnapshot
        {
            RefreshedAt = DateTimeOffset.Now,
            IsLinux = true,
            IsElevated = PrivilegeCheck.IsElevated(),
            IsSupported = true,
            Note = lstNotes.Count == 0 ? null : string.Join(" ", lstNotes),
            Volumes = lstVolumes,
            UnmountedDevices = lstUnmounted
        };
    }

    private static ulong SafeULong(Func<ulong> oFunc)
    {
        try
        {
            return oFunc();
        }
        catch
        {
            return 0;
        }
    }

    private static string SafeString(Func<string> oFunc)
    {
        try
        {
            return oFunc() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}

/// <summary>Linux 磁盘辅助方法：lsblk / /proc/self/mounts 解析。</summary>
internal static class LinuxDiskInfo
{
    internal sealed class MountEntry
    {
        public string Source { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string FsType { get; set; } = string.Empty;
    }

    internal sealed class LsblkNode
    {
        public string Name { get; set; } = string.Empty;
        public string KName { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public string FsType { get; set; } = string.Empty;
        public string MountPoint { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string Transport { get; set; } = string.Empty;
        public ulong SizeBytes { get; set; }
        public bool IsMounted => !string.IsNullOrWhiteSpace(MountPoint);
        public LsblkNode? Parent { get; set; }
        public List<LsblkNode> Children { get; } = new();

        public string GetModel()
        {
            LsblkNode? oCurrent = this;
            while (oCurrent != null)
            {
                if (!string.IsNullOrWhiteSpace(oCurrent.Model))
                {
                    return oCurrent.Model.Trim();
                }

                oCurrent = oCurrent.Parent;
            }

            return string.Empty;
        }
    }

    internal sealed class LsblkResult
    {
        public bool Success { get; set; }
        public List<LsblkNode> AllNodes { get; } = new();
    }

    internal sealed class UsageInfo
    {
        public ulong TotalBytes { get; set; }
        public ulong FreeBytes { get; set; }
    }

    internal sealed class UsageResult
    {
        public bool Success { get; set; }
        public Dictionary<string, UsageInfo> Usage { get; } = new(StringComparer.Ordinal);
    }

    internal static async Task<LsblkResult> ReadLsblkAsync(AppLogger oLogger, CancellationToken oOuterToken)
    {
        LsblkResult oResult = new();
        using CancellationTokenSource oCts = CancellationTokenSource.CreateLinkedTokenSource(oOuterToken);
        oCts.CancelAfter(TimeSpan.FromSeconds(3));

        try
        {
            ProcessStartInfo oStartInfo = new()
            {
                FileName = "lsblk",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            foreach (string sArgument in new[] { "-J", "-b", "-o", "NAME,KNAME,TYPE,SIZE,FSTYPE,MOUNTPOINT,MODEL,PKNAME,TRAN,LABEL" })
            {
                oStartInfo.ArgumentList.Add(sArgument);
            }

            using Process oProcess = Process.Start(oStartInfo) ?? throw new InvalidOperationException("无法启动 lsblk");
            Task<string> oOutputTask = oProcess.StandardOutput.ReadToEndAsync(oCts.Token);
            Task<string> oErrorTask = oProcess.StandardError.ReadToEndAsync(oCts.Token);

            try
            {
                await oProcess.WaitForExitAsync(oCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    oProcess.Kill(entireProcessTree: true);
                }
                catch
                {
                    // ignored
                }

                oLogger.Warn("执行 lsblk 超时（3 秒），已终止进程");
                return oResult;
            }

            string sJson = await oOutputTask.ConfigureAwait(false);
            _ = await oErrorTask.ConfigureAwait(false);
            if (oProcess.ExitCode != 0 || string.IsNullOrWhiteSpace(sJson))
            {
                oLogger.Warn("lsblk 返回非零退出码或空输出");
                return oResult;
            }

            using JsonDocument oDocument = JsonDocument.Parse(sJson);
            if (!oDocument.RootElement.TryGetProperty("blockdevices", out JsonElement oDevices) ||
                oDevices.ValueKind != JsonValueKind.Array)
            {
                return oResult;
            }

            foreach (JsonElement oElement in oDevices.EnumerateArray())
            {
                ParseNode(oElement, null, oResult.AllNodes);
            }

            oResult.Success = true;
        }
        catch (Exception oException)
        {
            oLogger.Warn($"解析 lsblk 输出失败：{oException.Message}");
        }

        return oResult;
    }

    internal static async Task<UsageResult> ReadUsageAsync(AppLogger oLogger, CancellationToken oOuterToken)
    {
        UsageResult oResult = new();
        using CancellationTokenSource oCts = CancellationTokenSource.CreateLinkedTokenSource(oOuterToken);
        oCts.CancelAfter(TimeSpan.FromSeconds(2));

        string sDfExecutable = File.Exists("/bin/df")
            ? "/bin/df"
            : File.Exists("/usr/bin/df")
                ? "/usr/bin/df"
                : "df";

        try
        {
            ProcessStartInfo oStartInfo = new()
            {
                FileName = sDfExecutable,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            foreach (string sArgument in new[] { "-P", "-k", "-T", "-l" })
            {
                oStartInfo.ArgumentList.Add(sArgument);
            }

            using Process oProcess = Process.Start(oStartInfo) ?? throw new InvalidOperationException("无法启动 df");
            Task<string> oOutputTask = oProcess.StandardOutput.ReadToEndAsync(oCts.Token);
            Task<string> oErrorTask = oProcess.StandardError.ReadToEndAsync(oCts.Token);

            try
            {
                await oProcess.WaitForExitAsync(oCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    oProcess.Kill(entireProcessTree: true);
                }
                catch
                {
                    // ignored
                }

                oLogger.Warn("执行 df 超时（2 秒），已终止进程；容量数据将暂时缺失");
                return oResult;
            }

            string sOutput = await oOutputTask.ConfigureAwait(false);
            _ = await oErrorTask.ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(sOutput))
            {
                oLogger.Warn("df 未返回容量数据");
                return oResult;
            }

            bool bFirstLine = true;
            foreach (string sLine in sOutput.Split('\n'))
            {
                if (bFirstLine)
                {
                    bFirstLine = false;
                    continue;
                }

                string sTrimmed = sLine.Trim();
                if (sTrimmed.Length == 0)
                {
                    continue;
                }

                string[] arrFields = sTrimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (arrFields.Length < 7 ||
                    !ulong.TryParse(arrFields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong uTotalKb) ||
                    !ulong.TryParse(arrFields[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong uFreeKb))
                {
                    continue;
                }

                string sTarget = UnescapeMountField(string.Join(' ', arrFields.Skip(6)));
                if (string.IsNullOrWhiteSpace(sTarget))
                {
                    continue;
                }

                try
                {
                    oResult.Usage[sTarget] = new UsageInfo
                    {
                        TotalBytes = checked(uTotalKb * 1024UL),
                        FreeBytes = checked(uFreeKb * 1024UL)
                    };
                }
                catch (OverflowException)
                {
                    // 忽略异常大的容量值。
                }
            }

            oResult.Success = oResult.Usage.Count > 0;
        }
        catch (Exception oException)
        {
            oLogger.Warn($"读取 df 容量信息失败：{oException.Message}");
        }

        return oResult;
    }

    private static void ParseNode(JsonElement oElement, LsblkNode? oParent, List<LsblkNode> lstAllNodes)
    {
        LsblkNode oNode = new()
        {
            Name = GetString(oElement, "name"),
            KName = GetString(oElement, "kname"),
            Type = GetString(oElement, "type"),
            FsType = GetString(oElement, "fstype"),
            MountPoint = GetString(oElement, "mountpoint"),
            Model = GetString(oElement, "model"),
            Label = GetString(oElement, "label"),
            Transport = GetString(oElement, "tran"),
            Parent = oParent
        };

        if (ulong.TryParse(GetString(oElement, "size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong uSize))
        {
            oNode.SizeBytes = uSize;
        }

        lstAllNodes.Add(oNode);
        oParent?.Children.Add(oNode);

        if (oElement.TryGetProperty("children", out JsonElement oChildren) && oChildren.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement oChild in oChildren.EnumerateArray())
            {
                ParseNode(oChild, oNode, lstAllNodes);
            }
        }
    }

    private static string GetString(JsonElement oElement, string sName)
    {
        if (!oElement.TryGetProperty(sName, out JsonElement oValue))
        {
            return string.Empty;
        }

        return oValue.ValueKind switch
        {
            JsonValueKind.String => oValue.GetString()?.Trim() ?? string.Empty,
            JsonValueKind.Number => oValue.ToString(),
            _ => string.Empty
        };
    }

    internal static List<MountEntry> ReadMounts()
    {
        List<MountEntry> lstEntries = new();
        try
        {
            foreach (string sLine in File.ReadLines("/proc/self/mounts"))
            {
                string[] arrParts = sLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (arrParts.Length < 3)
                {
                    continue;
                }

                lstEntries.Add(new MountEntry
                {
                    Source = UnescapeMountField(arrParts[0]),
                    Target = UnescapeMountField(arrParts[1]),
                    FsType = UnescapeMountField(arrParts[2])
                });
            }
        }
        catch
        {
            // ignored
        }

        return lstEntries;
    }

    private static string UnescapeMountField(string sValue)
    {
        if (!sValue.Contains('\\'))
        {
            return sValue;
        }

        StringBuilder oBuilder = new(sValue.Length);
        for (int i = 0; i < sValue.Length; i++)
        {
            if (sValue[i] == '\\' && i + 3 < sValue.Length &&
                sValue[i + 1] is >= '0' and <= '7' &&
                sValue[i + 2] is >= '0' and <= '7' &&
                sValue[i + 3] is >= '0' and <= '7')
            {
                int iCode = (sValue[i + 1] - '0') * 64 + (sValue[i + 2] - '0') * 8 + (sValue[i + 3] - '0');
                oBuilder.Append((char)iCode);
                i += 3;
            }
            else
            {
                oBuilder.Append(sValue[i]);
            }
        }

        return oBuilder.ToString();
    }

    internal static string GetDeviceBaseName(string sDevice)
    {
        string sValue = sDevice;
        if (sValue.StartsWith("/dev/mapper/", StringComparison.Ordinal))
        {
            return sValue["/dev/mapper/".Length..];
        }

        if (sValue.StartsWith("/dev/", StringComparison.Ordinal))
        {
            return sValue["/dev/".Length..];
        }

        return Path.GetFileName(sValue);
    }

    internal static bool IsMountableLeaf(LsblkNode oNode)
    {
        if (oNode.Children.Count > 0)
        {
            return false;
        }

        if (oNode.Type is not ("part" or "disk" or "lvm"))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(oNode.FsType))
        {
            return false;
        }

        string[] arrIgnoredFs = { "swap", "crypto_LUKS", "LVM2_member", "linux_raid_member", "zfs_member", "swap" };
        return !arrIgnoredFs.Contains(oNode.FsType, StringComparer.OrdinalIgnoreCase);
    }

    internal static string GetDevicePath(LsblkNode oNode)
    {
        if (oNode.Type == "lvm")
        {
            string sMapperPath = "/dev/mapper/" + oNode.Name;
            if (File.Exists(sMapperPath))
            {
                return sMapperPath;
            }

            if (!string.IsNullOrWhiteSpace(oNode.KName))
            {
                return "/dev/" + oNode.KName;
            }
        }

        if (!string.IsNullOrWhiteSpace(oNode.Name))
        {
            return "/dev/" + oNode.Name;
        }

        return string.Empty;
    }
}
