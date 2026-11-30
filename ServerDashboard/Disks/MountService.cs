using System.Globalization;
using ServerDashboard.Logging;
using ServerDashboard.Security;
using ServerDashboard.Services;

namespace ServerDashboard.Disks;

/// <summary>挂载操作结果。</summary>
public sealed class MountOutcome
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? Output { get; set; }
    public string? MountPoint { get; set; }
}

/// <summary>
/// Linux 下将未挂载设备挂载到 /mnt/{name}；管理员模式允许传入任意绝对路径。
/// 普通模式及默认挂载点强制位于 /mnt/ 下。
/// </summary>
public sealed class MountService
{
    private readonly DiskService oDiskService;
    private readonly CommandRunner oCommandRunner;
    private readonly AppLogger oLogger;

    public MountService(DiskService oDiskService, CommandRunner oCommandRunner, AppLogger oLogger)
    {
        this.oDiskService = oDiskService;
        this.oCommandRunner = oCommandRunner;
        this.oLogger = oLogger;
    }

    public async Task<MountOutcome> MountAsync(
        string sDevice,
        string? sMountName,
        bool bAllowArbitraryPath = false,
        CancellationToken oCancellationToken = default)
    {
        if (!OperatingSystem.IsLinux())
        {
            return Error("挂载功能仅在 Linux 环境下可用。");
        }

        if (!PrivilegeCheck.IsElevated())
        {
            return Error("挂载操作需要 root 权限，请以 root 或通过 systemd 服务运行程序。");
        }

        string sNormalizedDevice = (sDevice ?? string.Empty).Trim();
        if (!sNormalizedDevice.StartsWith("/dev/", StringComparison.Ordinal) ||
            sNormalizedDevice.Contains("..", StringComparison.Ordinal) ||
            sNormalizedDevice.Length > 256)
        {
            return Error("设备路径不合法。");
        }

        DiskSnapshot oSnapshot = await oDiskService.GetSnapshotAsync(bForceRefresh: true, oCancellationToken).ConfigureAwait(false);
        UnmountedDevice? oDevice = oSnapshot.UnmountedDevices
            .FirstOrDefault(o => string.Equals(o.Device, sNormalizedDevice, StringComparison.Ordinal));
        if (oDevice == null)
        {
            return Error("该设备不在当前未挂载设备列表中，可能已被挂载或已移除。");
        }

        string sRequested = string.IsNullOrWhiteSpace(sMountName)
            ? Path.GetFileName(sNormalizedDevice)
            : sMountName.Trim();

        string sFullTarget;
        if (bAllowArbitraryPath && sRequested.StartsWith("/", StringComparison.Ordinal))
        {
            if (sRequested.Contains("..", StringComparison.Ordinal) ||
                sRequested.Length > 512 ||
                sRequested.Contains('\0'))
            {
                return Error("挂载点路径不合法。");
            }

            try
            {
                sFullTarget = Path.GetFullPath(sRequested).TrimEnd('/');
            }
            catch
            {
                return Error("挂载点路径不合法。");
            }

            if (sFullTarget.Length == 0)
            {
                sFullTarget = "/";
            }

            if (IsProtectedMountPoint(sFullTarget))
            {
                return Error($"挂载点 {sFullTarget} 是关键系统路径，禁止通过面板挂载。");
            }
        }
        else
        {
            if (!bAllowArbitraryPath && sRequested.StartsWith("/", StringComparison.Ordinal))
            {
                return Error("挂载到任意路径需要管理员模式，请先在左下角输入管理员密码。");
            }

            if (!InjectionGuard.TryNormalizeMountName(sRequested, out string sSafeName, out string sReason))
            {
                return Error(sReason);
            }

            string sTarget = Path.Combine("/mnt", sSafeName);
            try
            {
                sFullTarget = Path.GetFullPath(sTarget);
            }
            catch
            {
                return Error("挂载点路径不合法。");
            }

            if (!sFullTarget.StartsWith("/mnt/", StringComparison.Ordinal) || sFullTarget == "/mnt")
            {
                return Error("挂载点必须位于 /mnt/ 目录内。");
            }
        }

        if (IsAlreadyMounted(sFullTarget))
        {
            return Error($"挂载点 {sFullTarget} 已被占用，请选择其他路径。");
        }

        try
        {
            if (!Directory.Exists("/mnt"))
            {
                Directory.CreateDirectory("/mnt");
            }

            if (!Directory.Exists(sFullTarget))
            {
                Directory.CreateDirectory(sFullTarget);
            }
        }
        catch (Exception oException)
        {
            oLogger.Error($"创建挂载点 {sFullTarget} 失败", oException);
            return Error($"创建挂载点失败：{oException.Message}");
        }

        string sMountExecutable = File.Exists("/bin/mount")
            ? "/bin/mount"
            : File.Exists("/usr/bin/mount")
                ? "/usr/bin/mount"
                : "mount";

        oLogger.Info($"尝试挂载设备 {sNormalizedDevice} 到 {sFullTarget}");
        CommandResult oResult = await oCommandRunner
            .RunDirectAsync(sMountExecutable, new[] { sNormalizedDevice, sFullTarget }, oCancellationToken)
            .ConfigureAwait(false);

        if (!oResult.Success)
        {
            string sErrorMessage = string.IsNullOrWhiteSpace(oResult.Output)
                ? $"mount 退出码 {oResult.ExitCode}"
                : oResult.Output;
            oLogger.Warn($"挂载 {sNormalizedDevice} 到 {sFullTarget} 失败：{sErrorMessage}");
            return new MountOutcome
            {
                Success = false,
                Message = "挂载失败。",
                Output = sErrorMessage,
                MountPoint = sFullTarget
            };
        }

        oDiskService.Invalidate();
        oLogger.Info($"挂载成功：{sNormalizedDevice} -> {sFullTarget}");
        return new MountOutcome
        {
            Success = true,
            Message = $"已成功将 {sNormalizedDevice} 挂载到 {sFullTarget}",
            Output = string.IsNullOrWhiteSpace(oResult.Output) ? null : oResult.Output,
            MountPoint = sFullTarget
        };
    }

    public async Task<MountOutcome> UnmountAsync(string sDevice, string sMountPoint, CancellationToken oCancellationToken = default)
    {
        if (!OperatingSystem.IsLinux())
        {
            return Error("卸载功能仅在 Linux 环境下可用。");
        }

        if (!PrivilegeCheck.IsElevated())
        {
            return Error("卸载操作需要 root 权限，请以 root 或通过 systemd 服务运行程序。");
        }

        string sNormalizedDevice = (sDevice ?? string.Empty).Trim();
        string sTarget = (sMountPoint ?? string.Empty).Trim();
        if (sTarget.Length > 1)
        {
            sTarget = sTarget.TrimEnd('/');
        }

        if (sTarget.Length == 0 ||
            !sTarget.StartsWith("/", StringComparison.Ordinal) ||
            sTarget.Contains("..", StringComparison.Ordinal) ||
            sTarget.Length > 512)
        {
            return Error("挂载点路径不合法。");
        }

        if (IsProtectedMountPoint(sTarget))
        {
            return Error($"挂载点 {sTarget} 是关键系统挂载点，禁止通过面板卸载。");
        }

        DiskSnapshot oSnapshot = await oDiskService.GetSnapshotAsync(bForceRefresh: true, oCancellationToken).ConfigureAwait(false);
        MountedVolume? oVolume = oSnapshot.Volumes.FirstOrDefault(o =>
            string.Equals(o.MountPoint, sTarget, StringComparison.Ordinal));
        if (oVolume == null)
        {
            return Error("该挂载点不在当前已挂载卷列表中，可能已被卸载或已移除。");
        }

        if (!string.IsNullOrWhiteSpace(sNormalizedDevice) &&
            !string.Equals(oVolume.Device, sNormalizedDevice, StringComparison.Ordinal))
        {
            return Error("设备与挂载点不匹配，已拒绝卸载请求。");
        }

        if (!IsAlreadyMounted(sTarget))
        {
            return Error($"挂载点 {sTarget} 当前未挂载。");
        }

        string sUmountExecutable = File.Exists("/bin/umount")
            ? "/bin/umount"
            : File.Exists("/usr/bin/umount")
                ? "/usr/bin/umount"
                : "umount";

        oLogger.Info($"尝试卸载挂载点 {sTarget}（设备 {oVolume.Device}）");
        CommandResult oResult = await oCommandRunner
            .RunDirectAsync(sUmountExecutable, new[] { sTarget }, oCancellationToken)
            .ConfigureAwait(false);

        if (!oResult.Success)
        {
            string sErrorMessage = string.IsNullOrWhiteSpace(oResult.Output)
                ? $"umount 退出码 {oResult.ExitCode}"
                : oResult.Output;
            oLogger.Warn($"卸载 {sTarget} 失败：{sErrorMessage}");
            return new MountOutcome
            {
                Success = false,
                Message = "卸载失败。",
                Output = sErrorMessage,
                MountPoint = sTarget
            };
        }

        oDiskService.Invalidate();
        oLogger.Info($"卸载成功：{sTarget}");
        return new MountOutcome
        {
            Success = true,
            Message = $"已成功卸载 {sTarget}",
            Output = string.IsNullOrWhiteSpace(oResult.Output) ? null : oResult.Output,
            MountPoint = sTarget
        };
    }

    private static bool IsProtectedMountPoint(string sMountPoint)
    {
        return sMountPoint is "/" or "/boot" or "/boot/efi" or "/proc" or "/sys" or "/dev";
    }

    private static bool IsAlreadyMounted(string sTarget)
    {
        try
        {
            foreach (string sLine in File.ReadLines("/proc/self/mounts"))
            {
                string[] arrParts = sLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (arrParts.Length < 2)
                {
                    continue;
                }

                string sMountPoint = arrParts[1]
                    .Replace("\\040", " ", StringComparison.Ordinal)
                    .Replace("\\011", "\t", StringComparison.Ordinal)
                    .Replace("\\134", "\\", StringComparison.Ordinal);

                if (string.Equals(sMountPoint, sTarget, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        catch
        {
            // ignored
        }

        return false;
    }

    private static MountOutcome Error(string sMessage)
    {
        return new MountOutcome { Success = false, Message = sMessage };
    }
}
