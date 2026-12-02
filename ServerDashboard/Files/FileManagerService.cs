using System.Globalization;
using System.Text.RegularExpressions;
using ServerDashboard.Logging;
using ServerDashboard.Services;
using ServerDashboard.Users;

namespace ServerDashboard.Files;

public sealed class FileEntryInfo
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public bool IsSymlink { get; set; }
    public ulong SizeBytes { get; set; }
    public DateTimeOffset ModifiedAt { get; set; }
    public string Owner { get; set; } = string.Empty;
    public string Group { get; set; } = string.Empty;
    public string Mode { get; set; } = string.Empty;
}

public sealed class FileListResponse
{
    public string Path { get; set; } = string.Empty;
    public string? ParentPath { get; set; }
    public List<string> Roots { get; set; } = new();
    public List<FileEntryInfo> Entries { get; set; } = new();
    public DateTimeOffset RefreshedAt { get; set; }
    public string? Note { get; set; }
    public bool IsLinux { get; set; }
}

public sealed class FilePermissionRequest
{
    public string Path { get; set; } = string.Empty;
    public string? Owner { get; set; }
    public string? Group { get; set; }
    public string? Mode { get; set; }
    public bool Recursive { get; set; }
}

public sealed class FileDeleteRequest
{
    public string Path { get; set; } = string.Empty;
    public bool Recursive { get; set; }
}

/// <summary>管理员文件管理：根目录浏览、上传/替换、删除、Linux 所有者与权限设置。</summary>
public sealed class FileManagerService
{
    private const int MaxEntries = 2000;
    private readonly AppLogger oLogger;
    private readonly CommandRunner oCommandRunner;

    public FileManagerService(AppLogger oLogger, CommandRunner oCommandRunner)
    {
        this.oLogger = oLogger;
        this.oCommandRunner = oCommandRunner;
    }

    public async Task<FileListResponse> GetAsync(string? sPath, CancellationToken oCancellationToken)
    {
        List<string> lstRoots = GetRoots();
        string sCurrent = NormalizeDirectory(sPath, lstRoots);
        FileListResponse oResponse = new()
        {
            Path = sCurrent,
            Roots = lstRoots,
            RefreshedAt = DateTimeOffset.Now,
            IsLinux = !OperatingSystem.IsWindows()
        };

        if (!Directory.Exists(sCurrent))
        {
            oResponse.Note = "目录不存在或无法访问";
            return oResponse;
        }

        string? sParent = GetParent(sCurrent);
        oResponse.ParentPath = sParent;

        Dictionary<string, LinuxAttributes> dictLinux = OperatingSystem.IsWindows()
            ? new Dictionary<string, LinuxAttributes>(StringComparer.Ordinal)
            : await ReadLinuxAttributesAsync(sCurrent, oCancellationToken).ConfigureAwait(false);

        try
        {
            foreach (string sEntry in Directory.EnumerateFileSystemEntries(sCurrent).Take(MaxEntries + 1))
            {
                if (oResponse.Entries.Count >= MaxEntries)
                {
                    oResponse.Note = $"目录条目过多，仅显示前 {MaxEntries} 项";
                    break;
                }

                try
                {
                    FileAttributes oAttributes = File.GetAttributes(sEntry);
                    bool bDirectory = oAttributes.HasFlag(FileAttributes.Directory);
                    bool bLink = oAttributes.HasFlag(FileAttributes.ReparsePoint);
                    string sName = Path.GetFileName(sEntry);
                    ulong ulSize = 0;
                    if (!bDirectory)
                    {
                        try
                        {
                            ulSize = (ulong)new FileInfo(sEntry).Length;
                        }
                        catch
                        {
                            ulSize = 0;
                        }
                    }

                    DateTimeOffset tsModified = new(File.GetLastWriteTimeUtc(sEntry), TimeSpan.Zero);
                    dictLinux.TryGetValue(sName, out LinuxAttributes? oAttributesInfo);
                    oResponse.Entries.Add(new FileEntryInfo
                    {
                        Name = sName,
                        FullPath = sEntry,
                        IsDirectory = bDirectory,
                        IsSymlink = bLink,
                        SizeBytes = ulSize,
                        ModifiedAt = tsModified,
                        Owner = oAttributesInfo?.Owner ?? string.Empty,
                        Group = oAttributesInfo?.Group ?? string.Empty,
                        Mode = oAttributesInfo?.Mode ?? ReadModeFallback(sEntry)
                    });
                }
                catch
                {
                    // 单个文件不可访问时跳过。
                }
            }
        }
        catch (Exception oException)
        {
            oLogger.Warn($"读取目录 {sCurrent} 失败：{oException.Message}");
            oResponse.Note = "读取目录失败：" + oException.Message;
        }

        oResponse.Entries = oResponse.Entries
            .OrderByDescending(o => o.IsDirectory)
            .ThenBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return oResponse;
    }

    public async Task<MutationOutcome> UploadAsync(
        string sDirectory,
        string sFileName,
        Stream oContent,
        bool bOverwrite,
        CancellationToken oCancellationToken)
    {
        string sDirectoryFull = NormalizeDirectory(sDirectory, GetRoots());
        if (!Directory.Exists(sDirectoryFull))
        {
            return MutationOutcome.Fail("目标目录不存在");
        }

        string sSafeName = Path.GetFileName(sFileName);
        if (string.IsNullOrWhiteSpace(sSafeName) || sSafeName is "." or ".." ||
            sSafeName.Contains('/') || sSafeName.Contains('\\') || sSafeName.Contains('\0'))
        {
            return MutationOutcome.Fail("文件名无效");
        }

        string sTarget = Path.Combine(sDirectoryFull, sSafeName);
        if (Directory.Exists(sTarget))
        {
            return MutationOutcome.Fail("目标路径是目录，不能覆盖");
        }

        if (File.Exists(sTarget) && !bOverwrite)
        {
            return MutationOutcome.Fail("同名文件已存在，请确认后选择替换");
        }

        string sTemp = Path.Combine(sDirectoryFull, $".dashboard-upload-{Guid.NewGuid():N}.tmp");
        bool bExisted = File.Exists(sTarget);
        try
        {
            await using (FileStream oFile = new(
                sTemp,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                1024 * 1024,
                useAsync: true))
            {
                await oContent.CopyToAsync(oFile, 1024 * 1024, oCancellationToken).ConfigureAwait(false);
                await oFile.FlushAsync(oCancellationToken).ConfigureAwait(false);
            }

            File.Move(sTemp, sTarget, overwrite: bOverwrite);
            return MutationOutcome.Ok(bExisted && bOverwrite ? "文件已替换" : "文件已上传");
        }
        catch (Exception oException)
        {
            oLogger.Warn($"上传文件 {sTarget} 失败：{oException.Message}");
            return MutationOutcome.Fail("上传文件失败", oException.Message);
        }
        finally
        {
            try
            {
                if (File.Exists(sTemp))
                {
                    File.Delete(sTemp);
                }
            }
            catch
            {
                // ignored
            }
        }
    }

    public bool TryGetDownloadFile(
        string? sPath,
        out string sFullPath,
        out string sFileName,
        out long lLength,
        out string? sError)
    {
        sFullPath = string.Empty;
        sFileName = string.Empty;
        lLength = 0;
        sError = null;

        if (!TryNormalizeExistingPath(sPath, out string sFull, out string? sPathError))
        {
            sError = sPathError ?? "路径无效";
            return false;
        }

        if (Directory.Exists(sFull))
        {
            sError = "不能下载目录";
            return false;
        }

        try
        {
            FileInfo oInfo = new(sFull);
            if (!oInfo.Exists)
            {
                sError = "文件不存在";
                return false;
            }

            sFullPath = oInfo.FullName;
            sFileName = oInfo.Name;
            lLength = oInfo.Length;
            return true;
        }
        catch (Exception oException)
        {
            sError = "读取文件失败：" + oException.Message;
            return false;
        }
    }

    public async Task<MutationOutcome> DeleteAsync(string sPath, bool bRecursive, CancellationToken oCancellationToken)
    {
        await Task.Yield();
        if (!TryNormalizeExistingPath(sPath, out string sFull, out string? sError))
        {
            return MutationOutcome.Fail(sError ?? "路径无效");
        }

        if (IsProtectedDeletionPath(sFull))
        {
            return MutationOutcome.Fail("根目录、系统关键目录或程序目录不允许删除");
        }

        try
        {
            if (Directory.Exists(sFull))
            {
                bool bHasChildren = Directory.EnumerateFileSystemEntries(sFull).Any();
                if (bHasChildren && !bRecursive)
                {
                    return MutationOutcome.Fail("目录非空；请勾选递归删除");
                }

                Directory.Delete(sFull, recursive: bRecursive);
                return MutationOutcome.Ok(bHasChildren ? "已删除目录及其全部内容" : "已删除空目录");
            }

            if (File.Exists(sFull))
            {
                File.Delete(sFull);
                return MutationOutcome.Ok("已删除");
            }

            return MutationOutcome.Fail("文件或目录不存在");
        }
        catch (Exception oException)
        {
            oLogger.Warn($"删除 {sFull} 失败：{oException.Message}");
            return MutationOutcome.Fail("删除失败", oException.Message);
        }
    }

    public async Task<MutationOutcome> SetPermissionsAsync(FilePermissionRequest oRequest, CancellationToken oCancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            return MutationOutcome.Fail("所有者和权限修改仅支持 Linux");
        }

        if (!TryNormalizeExistingPath(oRequest.Path, out string sFull, out string? sError))
        {
            return MutationOutcome.Fail(sError ?? "路径无效");
        }

        if (IsRootPath(sFull))
        {
            return MutationOutcome.Fail("不能修改根目录的所有者或权限");
        }

        string sOwner = (oRequest.Owner ?? string.Empty).Trim();
        string sGroup = (oRequest.Group ?? string.Empty).Trim();
        string sMode = (oRequest.Mode ?? string.Empty).Trim();
        bool bDirectory = Directory.Exists(sFull);
        bool bRecursive = bDirectory && oRequest.Recursive;

        if (string.IsNullOrEmpty(sOwner) && string.IsNullOrEmpty(sGroup) && string.IsNullOrEmpty(sMode))
        {
            return MutationOutcome.Fail("请至少填写所有者、所有组或权限模式");
        }

        if (!string.IsNullOrWhiteSpace(sOwner) && !IsSafeUnixName(sOwner))
        {
            return MutationOutcome.Fail("所有者名称无效");
        }

        if (!string.IsNullOrWhiteSpace(sGroup) && !IsSafeUnixName(sGroup))
        {
            return MutationOutcome.Fail("所有组名称无效");
        }

        if (!string.IsNullOrWhiteSpace(sMode) && !Regex.IsMatch(sMode, @"^0?[0-7]{3}$"))
        {
            return MutationOutcome.Fail("权限模式应为三位或四位八进制数字，例如 750");
        }

        string sTarget = !string.IsNullOrWhiteSpace(sOwner) && !string.IsNullOrWhiteSpace(sGroup)
            ? $"{sOwner}:{sGroup}"
            : !string.IsNullOrWhiteSpace(sOwner)
                ? sOwner
                : $":{sGroup}";
        if (!string.IsNullOrWhiteSpace(sOwner) || !string.IsNullOrWhiteSpace(sGroup))
        {
            List<string> lstChown = new();
            if (bRecursive)
            {
                lstChown.Add("-R");
            }

            lstChown.Add(sTarget);
            lstChown.Add(sFull);
            CommandResult oChown = await oCommandRunner.RunDirectAsync("chown", lstChown, oCancellationToken).ConfigureAwait(false);
            if (!oChown.Success)
            {
                return MutationOutcome.Fail("修改所有者失败", oChown.Output);
            }
        }

        if (!string.IsNullOrWhiteSpace(sMode))
        {
            List<string> lstChmod = new();
            if (bRecursive)
            {
                lstChmod.Add("-R");
            }

            lstChmod.Add(sMode);
            lstChmod.Add(sFull);
            CommandResult oChmod = await oCommandRunner.RunDirectAsync("chmod", lstChmod, oCancellationToken).ConfigureAwait(false);
            if (!oChmod.Success)
            {
                return MutationOutcome.Fail("修改权限失败", oChmod.Output);
            }
        }

        return MutationOutcome.Ok(bRecursive ? "已递归更新所有者和权限" : "已更新所有者和权限");
    }

    public static List<string> GetRoots()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new List<string> { "/" };
        }

        try
        {
            return DriveInfo.GetDrives()
                .Where(o => o.IsReady)
                .Select(o => o.RootDirectory.FullName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            string sRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            return new List<string> { sRoot };
        }
    }

    private static string NormalizeDirectory(string? sPath, List<string> lstRoots)
    {
        string sRoot = lstRoots.FirstOrDefault() ?? (OperatingSystem.IsWindows() ? "C:\\" : "/");
        if (string.IsNullOrWhiteSpace(sPath))
        {
            return sRoot;
        }

        try
        {
            string sFull = Path.GetFullPath(sPath.Trim());
            return Directory.Exists(sFull) ? sFull : sFull;
        }
        catch
        {
            return sRoot;
        }
    }

    private bool TryNormalizeExistingPath(string? sPath, out string sFull, out string? sError)
    {
        sFull = string.Empty;
        sError = null;
        if (string.IsNullOrWhiteSpace(sPath) || sPath.Contains('\0'))
        {
            sError = "缺少路径";
            return false;
        }

        try
        {
            sFull = Path.GetFullPath(sPath.Trim());
        }
        catch (Exception oException)
        {
            sError = "路径无效：" + oException.Message;
            return false;
        }

        if (!File.Exists(sFull) && !Directory.Exists(sFull))
        {
            sError = "文件或目录不存在";
            return false;
        }

        return true;
    }

    private static string? GetParent(string sPath)
    {
        if (IsRootPath(sPath))
        {
            return null;
        }

        string? sParent = Path.GetDirectoryName(sPath);
        if (string.IsNullOrWhiteSpace(sParent))
        {
            return null;
        }

        try
        {
            string sFull = Path.GetFullPath(sParent);
            return IsRootPath(sFull) || Directory.Exists(sFull) ? sFull : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsRootPath(string sPath)
    {
        try
        {
            string sFull = Path.GetFullPath(sPath);
            string? sRoot = Path.GetPathRoot(sFull);
            return sRoot != null && string.Equals(
                sFull.TrimEnd(Path.DirectorySeparatorChar),
                sRoot.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsProtectedDeletionPath(string sPath)
    {
        string sFull;
        try
        {
            sFull = Path.GetFullPath(sPath);
        }
        catch
        {
            return true;
        }

        if (IsRootPath(sFull))
        {
            return true;
        }

        StringComparison oComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string sTrimmed = sFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        List<string> lstCritical = OperatingSystem.IsWindows()
            ? new List<string>
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Path.Combine(Path.GetPathRoot(sFull) ?? "C:\\", "Users"),
                Path.Combine(Path.GetPathRoot(sFull) ?? "C:\\", "Recovery"),
                Path.Combine(Path.GetPathRoot(sFull) ?? "C:\\", "System Volume Information")
            }
            : new List<string>
            {
                "/bin", "/boot", "/dev", "/etc", "/lib", "/lib64", "/opt", "/proc",
                "/root", "/run", "/sbin", "/sys", "/usr", "/var"
            };

        foreach (string sCritical in lstCritical.Where(o => !string.IsNullOrWhiteSpace(o)))
        {
            if (IsSameOrInside(sFull, sCritical, oComparison))
            {
                return true;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            return IsSameOrInside(sFull, ServerDashboard.AppPaths.BaseDirectory, oComparison) ||
                   IsSameOrInside(sFull, ServerDashboard.AppPaths.DataDirectory, oComparison);
        }

        // home/media/mnt/srv 本身不能删除，但其子目录允许管理员按需清理。
        foreach (string sTopLevel in new[] { "/home", "/media", "/mnt", "/srv" })
        {
            string sTrimmedTop = Path.GetFullPath(sTopLevel)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(sTrimmed, sTrimmedTop, oComparison))
            {
                return true;
            }
        }

        return IsSameOrInside(sFull, ServerDashboard.AppPaths.BaseDirectory, oComparison) ||
               IsSameOrInside(sFull, ServerDashboard.AppPaths.DataDirectory, oComparison);
    }

    private static bool IsSameOrInside(string sPath, string sDirectory, StringComparison oComparison)
    {
        if (string.IsNullOrWhiteSpace(sDirectory))
        {
            return false;
        }

        string sRoot = Path.GetFullPath(sDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string sFull = Path.GetFullPath(sPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(sFull, sRoot, oComparison) ||
               sFull.StartsWith(sRoot + Path.DirectorySeparatorChar, oComparison) ||
               sFull.StartsWith(sRoot + Path.AltDirectorySeparatorChar, oComparison);
    }

    private async Task<Dictionary<string, LinuxAttributes>> ReadLinuxAttributesAsync(string sDirectory, CancellationToken oCancellationToken)
    {
        Dictionary<string, LinuxAttributes> dict = new(StringComparer.Ordinal);
        try
        {
            using CancellationTokenSource oCts = CancellationTokenSource.CreateLinkedTokenSource(oCancellationToken);
            oCts.CancelAfter(TimeSpan.FromSeconds(8));
            CommandResult oResult = await oCommandRunner.RunDirectAsync(
                "find",
                new[] { sDirectory, "-maxdepth", "1", "-mindepth", "1", "-printf", "%f\\t%u\\t%g\\t%m\\n" },
                oCts.Token).ConfigureAwait(false);
            if (!oResult.Success)
            {
                return dict;
            }

            foreach (string sLine in oResult.Output.Split('\n'))
            {
                string[] arrParts = sLine.Split('\t');
                if (arrParts.Length >= 4)
                {
                    dict[arrParts[0]] = new LinuxAttributes(arrParts[1], arrParts[2], arrParts[3]);
                }
            }
        }
        catch (Exception oException)
        {
            oLogger.Info($"find 属性读取不可用：{oException.Message}");
        }

        return dict;
    }

    private static string ReadModeFallback(string sPath)
    {
        if (OperatingSystem.IsWindows())
        {
            return string.Empty;
        }

        try
        {
            return Convert.ToString((int)File.GetUnixFileMode(sPath), 8).PadLeft(4, '0');
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsSafeUnixName(string sName)
    {
        return Regex.IsMatch(sName, @"^[A-Za-z_][A-Za-z0-9_.-]{0,31}$", RegexOptions.CultureInvariant);
    }

    private sealed record LinuxAttributes(string Owner, string Group, string Mode);
}
