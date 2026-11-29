using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ServerDashboard.Logging;
using ServerDashboard.Security;

namespace ServerDashboard.Disks;

/// <summary>磁盘信息采集门面，带 3 秒缓存，避免 Web 轮询频繁调用系统命令。</summary>
public sealed class DiskService
{
    private readonly AppLogger oLogger;
    private readonly object oLock = new();
    private DiskSnapshot? oCachedSnapshot;
    private DateTime tsCachedAt = DateTime.MinValue;

    public DiskService(AppLogger oLogger)
    {
        this.oLogger = oLogger;
    }

    public DiskSnapshot GetSnapshot(bool bForceRefresh = false)
    {
        lock (oLock)
        {
            if (!bForceRefresh && oCachedSnapshot != null && DateTime.UtcNow - tsCachedAt < TimeSpan.FromSeconds(3))
            {
                return oCachedSnapshot;
            }

            DiskSnapshot oSnapshot = OperatingSystem.IsLinux() ? BuildLinuxSnapshot() : BuildWindowsSnapshot();
            oCachedSnapshot = oSnapshot;
            tsCachedAt = DateTime.UtcNow;
            return oSnapshot;
        }
    }

    public void Invalidate()
    {
        lock (oLock)
        {
            oCachedSnapshot = null;
            tsCachedAt = DateTime.MinValue;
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

    private DiskSnapshot BuildLinuxSnapshot()
    {
        List<MountedVolume> lstVolumes = new();
        List<UnmountedDevice> lstUnmounted = new();
        string? sNote = null;

        LinuxDiskInfo.LsblkResult oLsblk = LinuxDiskInfo.ReadLsblk(oLogger);
        if (!oLsblk.Success)
        {
            sNote = "未获取到 lsblk 输出（请确认已安装 util-linux）；磁盘型号与未挂载设备列表可能不完整。";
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
                try
                {
                    DriveInfo oDrive = new(oMount.Target);
                    if (oDrive.IsReady)
                    {
                        uTotal = (ulong)Math.Max(0, oDrive.TotalSize);
                        uFree = (ulong)Math.Max(0, oDrive.TotalFreeSpace);
                    }
                }
                catch
                {
                    // 某些特殊挂载点不支持 statvfs。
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
            Note = sNote,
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

    internal static LsblkResult ReadLsblk(AppLogger oLogger)
    {
        LsblkResult oResult = new();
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
            Task<string> oOutputTask = oProcess.StandardOutput.ReadToEndAsync();
            Task<string> oErrorTask = oProcess.StandardError.ReadToEndAsync();
            if (!oProcess.WaitForExit(5000))
            {
                try
                {
                    oProcess.Kill(entireProcessTree: true);
                }
                catch
                {
                    // ignored
                }

                oLogger.Warn("执行 lsblk 超时");
                return oResult;
            }

            string sJson = oOutputTask.GetAwaiter().GetResult();
            _ = oErrorTask.GetAwaiter().GetResult();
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
