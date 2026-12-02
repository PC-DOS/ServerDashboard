using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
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

public sealed class FileMkdirRequest
{
    public string ParentPath { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public sealed class FileOperationRequest
{
    public List<string> Paths { get; set; } = new();
    public string DestinationPath { get; set; } = string.Empty;
    public bool Overwrite { get; set; }
}

public sealed class FileArchiveRequest
{
    public List<string> Paths { get; set; } = new();
    public string DestinationPath { get; set; } = string.Empty;
    public string ArchiveName { get; set; } = string.Empty;
    public string Format { get; set; } = "zip";
    public bool Overwrite { get; set; }
}

public sealed class FileExtractRequest
{
    public string Path { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
    public bool Overwrite { get; set; }
}

public sealed class StagedUploadFile
{
    public string TempPath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public long Length { get; set; }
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

    public MutationOutcome CreateDirectory(FileMkdirRequest oRequest)
    {
        if (!TryNormalizeDirectoryPath(oRequest.ParentPath, out string sParent, out string? sError))
        {
            return MutationOutcome.Fail(sError ?? "父目录无效");
        }

        string sName = (oRequest.Name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(sName) || sName is "." or ".." ||
            sName.Contains('/') || sName.Contains('\\') || sName.Contains('\0'))
        {
            return MutationOutcome.Fail("目录名无效");
        }

        string sTarget = Path.Combine(sParent, sName);
        if (Directory.Exists(sTarget) || File.Exists(sTarget))
        {
            return MutationOutcome.Fail("同名文件或目录已存在");
        }

        try
        {
            Directory.CreateDirectory(sTarget);
            return MutationOutcome.Ok("目录已创建");
        }
        catch (Exception oException)
        {
            return MutationOutcome.Fail("创建目录失败", oException.Message);
        }
    }

    public async Task<string> UploadStagedAsync(
        IReadOnlyList<StagedUploadFile> lstFiles,
        string sDirectory,
        bool bOverwrite,
        CancellationToken oCancellationToken,
        IProgress<FileTaskProgress> oProgress)
    {
        try
        {
            List<(string Source, string Name)> lstSources = lstFiles
                .Where(o => !string.IsNullOrWhiteSpace(o.TempPath) && File.Exists(o.TempPath))
                .Select(o => (o.TempPath, o.FileName))
                .ToList();
            if (lstSources.Count == 0)
            {
                throw new InvalidOperationException("没有可用的上传文件");
            }

            if (!TryNormalizeDirectoryPath(sDirectory, out string sTargetDirectory, out string? sError))
            {
                throw new InvalidOperationException(sError ?? "目标目录无效");
            }

            string sResult = await CopyNamedEntriesAsync(
                lstSources,
                sTargetDirectory,
                bOverwrite,
                oCancellationToken,
                oProgress).ConfigureAwait(false);

            foreach (StagedUploadFile oFile in lstFiles)
            {
                try
                {
                    if (File.Exists(oFile.TempPath))
                    {
                        File.Delete(oFile.TempPath);
                    }
                }
                catch
                {
                    // ignored
                }
            }

            return sResult.Replace("已复制", "已上传", StringComparison.Ordinal);
        }
        finally
        {
            CleanupStagingFiles(lstFiles);
        }
    }

    public Task<string> CopyAsync(
        FileOperationRequest oRequest,
        bool bMove,
        CancellationToken oCancellationToken,
        IProgress<FileTaskProgress> oProgress)
    {
        return CopyOrMoveAsync(oRequest, bMove, oCancellationToken, oProgress);
    }

    public async Task<string> ArchiveAsync(
        FileArchiveRequest oRequest,
        CancellationToken oCancellationToken,
        IProgress<FileTaskProgress> oProgress)
    {
        if (!TryNormalizeDirectoryPath(oRequest.DestinationPath, out string sDestination, out string? sError))
        {
            throw new InvalidOperationException(sError ?? "目标目录无效");
        }

        List<string> lstSources = NormalizeSourcePaths(oRequest.Paths);
        if (lstSources.Count == 0)
        {
            throw new InvalidOperationException("请选择要打包的文件或目录");
        }

        string sFormat = NormalizeArchiveFormat(oRequest.Format);
        string sName = NormalizeArchiveName(oRequest.ArchiveName, sFormat);
        string sTarget = Path.Combine(sDestination, sName);
        if ((File.Exists(sTarget) || Directory.Exists(sTarget)) && !oRequest.Overwrite)
        {
            throw new InvalidOperationException("目标压缩包已存在");
        }

        string sTemp = Path.Combine(sDestination, $".dashboard-archive-{Guid.NewGuid():N}.tmp");
        string sBackup = sTarget + $".dashboard-backup-{Guid.NewGuid():N}";
        bool bHasBackup = false;
        try
        {
            int iTotal = lstSources.Sum(o => CountItems(o));
            int iDone = 0;
            if (sFormat == "zip")
            {
                await using FileStream oFile = new(sTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
                using ZipArchive oZip = new(oFile, ZipArchiveMode.Create, leaveOpen: true);
                foreach (string sSource in lstSources)
                {
                    await AddZipPathAsync(oZip, sSource, Path.GetFileName(sSource), iTotal, () => iDone, o => iDone = o, oProgress, oCancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                await using FileStream oFile = new(sTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
                Stream oArchiveStream = sFormat == "tar.gz"
                    ? new GZipStream(oFile, CompressionLevel.Fastest, leaveOpen: true)
                    : oFile;
                await using (oArchiveStream.ConfigureAwait(false))
                {
                    using TarWriter oWriter = new(oArchiveStream, leaveOpen: true);
                    foreach (string sSource in lstSources)
                    {
                        await AddTarPathAsync(oWriter, sSource, Path.GetFileName(sSource), iTotal, () => iDone, o => iDone = o, oProgress, oCancellationToken).ConfigureAwait(false);
                    }
                }
            }

            if (File.Exists(sTarget))
            {
                File.Move(sTarget, sBackup);
                bHasBackup = true;
            }

            File.Move(sTemp, sTarget);
            if (bHasBackup)
            {
                File.Delete(sBackup);
            }

            return $"已创建 {sName}";
        }
        catch
        {
            try
            {
                if (File.Exists(sTemp))
                {
                    File.Delete(sTemp);
                }

                if (bHasBackup && File.Exists(sBackup) && !File.Exists(sTarget))
                {
                    File.Move(sBackup, sTarget);
                }
            }
            catch
            {
                // ignored
            }

            throw;
        }
    }

    public async Task<string> ExtractAsync(
        FileExtractRequest oRequest,
        CancellationToken oCancellationToken,
        IProgress<FileTaskProgress> oProgress)
    {
        if (!TryNormalizeExistingPath(oRequest.Path, out string sArchive, out string? sError))
        {
            throw new InvalidOperationException(sError ?? "压缩包路径无效");
        }

        if (Directory.Exists(sArchive))
        {
            throw new InvalidOperationException("所选路径是目录，不是压缩包");
        }

        string sArchiveName = Path.GetFileName(sArchive);
        string? sFormat = DetectArchiveFormat(sArchiveName);
        if (sFormat == null)
        {
            throw new InvalidOperationException("仅支持 zip、tar、tar.gz、tgz 格式");
        }

        if (!TryNormalizeDirectoryPath(oRequest.DestinationPath, out string sDestination, out sError, bCreate: true))
        {
            throw new InvalidOperationException(sError ?? "目标目录无效");
        }

        bool bDestinationHasContent = Directory.EnumerateFileSystemEntries(sDestination).Any();
        if (bDestinationHasContent && !oRequest.Overwrite)
        {
            throw new InvalidOperationException("目标目录非空；请选择允许覆盖或选择空目录");
        }

        string sTemp = Path.Combine(
            ServerDashboard.AppPaths.DataDirectory,
            $"extract-{Guid.NewGuid():N}");
        Directory.CreateDirectory(sTemp);
        try
        {
            if (sFormat == "zip")
            {
                using ZipArchive oZip = ZipFile.OpenRead(sArchive);
                int iTotal = oZip.Entries.Count;
                int iDone = 0;
                foreach (ZipArchiveEntry oEntry in oZip.Entries)
                {
                    oCancellationToken.ThrowIfCancellationRequested();
                    string sFull = Path.GetFullPath(Path.Combine(sTemp, oEntry.FullName));
                    if (!IsSameOrInside(sFull, sTemp, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("压缩包包含非法路径");
                    }

                    if (string.IsNullOrEmpty(oEntry.Name))
                    {
                        Directory.CreateDirectory(sFull);
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(sFull)!);
                        await using Stream oInput = oEntry.Open();
                        await using FileStream oOutput = new(sFull, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
                        await oInput.CopyToAsync(oOutput, 64 * 1024, oCancellationToken).ConfigureAwait(false);
                    }

                    iDone++;
                    ReportProgress(oProgress, iTotal == 0 ? 100 : iDone * 100d / iTotal, null, null, iDone, iTotal, $"解包 {iDone}/{iTotal}");
                }
            }
            else
            {
                string sTarFile = sArchive;
                string? sDecompressed = null;
                if (sFormat == "tar.gz")
                {
                    sDecompressed = Path.Combine(sTemp, "archive.tar");
                    await using FileStream oInput = File.OpenRead(sArchive);
                    await using GZipStream oGzip = new(oInput, CompressionMode.Decompress);
                    await using FileStream oOutput = new(sDecompressed, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
                    await oGzip.CopyToAsync(oOutput, 64 * 1024, oCancellationToken).ConfigureAwait(false);
                    sTarFile = sDecompressed;
                }

                string sExtractDir = Path.Combine(sTemp, "content");
                Directory.CreateDirectory(sExtractDir);
                using (FileStream oTarStream = File.OpenRead(sTarFile))
                using (TarReader oTarReader = new(oTarStream, leaveOpen: false))
                {
                    TarEntry? oTarEntry;
                    while ((oTarEntry = oTarReader.GetNextEntry()) != null)
                    {
                        if (oTarEntry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
                        {
                            throw new InvalidOperationException("压缩包包含符号链接，已拒绝解包");
                        }

                        string sEntryPath = Path.GetFullPath(Path.Combine(sExtractDir, oTarEntry.Name));
                        if (!IsSameOrInside(sEntryPath, sExtractDir, StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException("压缩包包含非法路径");
                        }
                    }
                }

                TarFile.ExtractToDirectory(sTarFile, sExtractDir, overwriteFiles: true);
                if (sDecompressed != null)
                {
                    File.Delete(sDecompressed);
                }

                ReportProgress(oProgress, 80, null, null, null, null, "正在整理解包内容");
            }

            string sContentRoot = sFormat == "zip" ? sTemp : Path.Combine(sTemp, "content");
            await CommitExtractedAsync(sContentRoot, sDestination, oRequest.Overwrite, oCancellationToken).ConfigureAwait(false);
            return $"已解包到 {sDestination}";
        }
        finally
        {
            try
            {
                if (Directory.Exists(sTemp))
                {
                    Directory.Delete(sTemp, recursive: true);
                }
            }
            catch
            {
                // ignored
            }
        }
    }


    private async Task<string> CopyOrMoveAsync(
        FileOperationRequest oRequest,
        bool bMove,
        CancellationToken oCancellationToken,
        IProgress<FileTaskProgress> oProgress)
    {
        if (!TryNormalizeDirectoryPath(oRequest.DestinationPath, out string sDestination, out string? sError))
        {
            throw new InvalidOperationException(sError ?? "目标目录无效");
        }

        List<string> lstSources = NormalizeSourcePaths(oRequest.Paths);
        if (lstSources.Count == 0)
        {
            throw new InvalidOperationException("请选择要操作的文件或目录");
        }

        foreach (string sSource in lstSources)
        {
            if (IsSameOrInside(sDestination, sSource, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(sSource))
            {
                throw new InvalidOperationException("目标目录不能位于源目录内部");
            }
        }

        List<(string Source, string Name)> lstNamed = lstSources
            .Select(o => (o, Path.GetFileName(o.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))))
            .ToList();
        string sResult = await CopyNamedEntriesAsync(
            lstNamed,
            sDestination,
            oRequest.Overwrite,
            oCancellationToken,
            oProgress).ConfigureAwait(false);

        if (bMove)
        {
            foreach (string sSource in lstSources)
            {
                oCancellationToken.ThrowIfCancellationRequested();
                if (Directory.Exists(sSource))
                {
                    Directory.Delete(sSource, recursive: true);
                }
                else if (File.Exists(sSource))
                {
                    File.Delete(sSource);
                }
            }

            return sResult.Replace("已复制", "已移动", StringComparison.Ordinal);
        }

        return sResult;
    }

    private async Task<string> CopyNamedEntriesAsync(
        IReadOnlyList<(string Source, string Name)> lstSources,
        string sDestination,
        bool bOverwrite,
        CancellationToken oCancellationToken,
        IProgress<FileTaskProgress> oProgress)
    {
        if (lstSources.Count == 0)
        {
            throw new InvalidOperationException("没有可操作的文件");
        }

        HashSet<string> setNames = new(StringComparer.OrdinalIgnoreCase);
        List<CommitItem> lstCommit = new();
        long lTotalBytes = 0;
        int iTotalItems = 0;
        foreach ((string sSource, string sName) in lstSources)
        {
            string sSafeName = Path.GetFileName(sName);
            if (string.IsNullOrWhiteSpace(sSafeName) || sSafeName is "." or ".." ||
                sSafeName.Contains('/') || sSafeName.Contains('\\') || sSafeName.Contains('\0'))
            {
                throw new InvalidOperationException("目标文件名无效");
            }

            if (!setNames.Add(sSafeName))
            {
                throw new InvalidOperationException($"目标中存在重名项：{sSafeName}");
            }

            if (!File.Exists(sSource) && !Directory.Exists(sSource))
            {
                throw new InvalidOperationException($"源路径不存在：{sSource}");
            }

            string sTarget = Path.Combine(sDestination, sSafeName);
            if (string.Equals(Path.GetFullPath(sSource), Path.GetFullPath(sTarget), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("源路径和目标路径相同");
            }

            if ((File.Exists(sTarget) || Directory.Exists(sTarget)) && !bOverwrite)
            {
                throw new InvalidOperationException($"目标已存在：{sSafeName}");
            }

            lTotalBytes += EstimateSize(sSource);
            iTotalItems += CountItems(sSource);
        }

        long lDoneBytes = 0;
        int iDoneItems = 0;
        CopyState oCopyState = new();
        try
        {
            foreach ((string sSource, string sName) in lstSources)
            {
                oCancellationToken.ThrowIfCancellationRequested();
                string sTarget = Path.Combine(sDestination, Path.GetFileName(sName));
                string sTemp = Path.Combine(sDestination, $".dashboard-op-{Guid.NewGuid():N}");
                await CopyPathToTempAsync(sSource, sTemp, oCancellationToken, oProgress, () => lTotalBytes, () => iTotalItems, oCopyState).ConfigureAwait(false);
                lstCommit.Add(new CommitItem(sTemp, sTarget, null));
            }

            lDoneBytes = oCopyState.DoneBytes;
            iDoneItems = oCopyState.DoneItems;

            foreach (CommitItem oItem in lstCommit)
            {
                if (File.Exists(oItem.Target) || Directory.Exists(oItem.Target))
                {
                    string sBackup = oItem.Target + $".dashboard-backup-{Guid.NewGuid():N}";
                    if (Directory.Exists(oItem.Target))
                    {
                        Directory.Move(oItem.Target, sBackup);
                    }
                    else
                    {
                        File.Move(oItem.Target, sBackup);
                    }

                    oItem.Backup = sBackup;
                }

                if (Directory.Exists(oItem.Temp))
                {
                    Directory.Move(oItem.Temp, oItem.Target);
                }
                else
                {
                    File.Move(oItem.Temp, oItem.Target);
                }
            }

            foreach (CommitItem oItem in lstCommit)
            {
                if (oItem.Backup != null)
                {
                    if (Directory.Exists(oItem.Backup))
                    {
                        Directory.Delete(oItem.Backup, recursive: true);
                    }
                    else if (File.Exists(oItem.Backup))
                    {
                        File.Delete(oItem.Backup);
                    }
                }
            }

            ReportProgress(oProgress, 100, lTotalBytes, lTotalBytes, iDoneItems, iTotalItems, "已完成");
            return $"已复制 {lstCommit.Count} 项";
        }
        catch
        {
            foreach (CommitItem oItem in lstCommit)
            {
                try
                {
                    if (Directory.Exists(oItem.Temp))
                    {
                        Directory.Delete(oItem.Temp, recursive: true);
                    }
                    else if (File.Exists(oItem.Temp))
                    {
                        File.Delete(oItem.Temp);
                    }

                    if (Directory.Exists(oItem.Target) && oItem.Backup == null)
                    {
                        Directory.Delete(oItem.Target, recursive: true);
                    }
                    else if (File.Exists(oItem.Target) && oItem.Backup == null)
                    {
                        File.Delete(oItem.Target);
                    }

                    if (oItem.Backup != null)
                    {
                        if (Directory.Exists(oItem.Target))
                        {
                            Directory.Delete(oItem.Target, recursive: true);
                        }
                        else if (File.Exists(oItem.Target))
                        {
                            File.Delete(oItem.Target);
                        }

                        if (Directory.Exists(oItem.Backup))
                        {
                            Directory.Move(oItem.Backup, oItem.Target);
                        }
                        else if (File.Exists(oItem.Backup))
                        {
                            File.Move(oItem.Backup, oItem.Target);
                        }
                    }
                }
                catch
                {
                    // ignored
                }
            }

            throw;
        }
    }

    private async Task CopyPathToTempAsync(
        string sSource,
        string sTemp,
        CancellationToken oCancellationToken,
        IProgress<FileTaskProgress> oProgress,
        Func<long> getTotalBytes,
        Func<int> getTotalItems,
        CopyState oState)
    {
        if (Directory.Exists(sSource))
        {
            Directory.CreateDirectory(sTemp);
            foreach (string sEntry in Directory.EnumerateFileSystemEntries(sSource))
            {
                oCancellationToken.ThrowIfCancellationRequested();
                string sChild = Path.Combine(sTemp, Path.GetFileName(sEntry));
                await CopyPathToTempAsync(sEntry, sChild, oCancellationToken, oProgress, getTotalBytes, getTotalItems, oState).ConfigureAwait(false);
            }

            return;
        }

        if (!File.Exists(sSource))
        {
            throw new InvalidOperationException($"源文件不存在：{sSource}");
        }

        await using FileStream oInput = new(sSource, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        await using FileStream oOutput = new(sTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
        byte[] arrBuffer = new byte[64 * 1024];
        int iRead;
        while ((iRead = await oInput.ReadAsync(arrBuffer.AsMemory(0, arrBuffer.Length), oCancellationToken).ConfigureAwait(false)) > 0)
        {
            await oOutput.WriteAsync(arrBuffer.AsMemory(0, iRead), oCancellationToken).ConfigureAwait(false);
            oState.DoneBytes += iRead;
            ReportProgress(oProgress, null, oState.DoneBytes, getTotalBytes(), oState.DoneItems, getTotalItems(), $"正在复制 {Path.GetFileName(sSource)}");
        }

        oState.DoneItems++;
        File.SetLastWriteTimeUtc(sTemp, File.GetLastWriteTimeUtc(sSource));
    }

    private async Task AddZipPathAsync(
        ZipArchive oZip,
        string sSource,
        string sEntryName,
        int iTotalItems,
        Func<int> getDone,
        Action<int> setDone,
        IProgress<FileTaskProgress> oProgress,
        CancellationToken oCancellationToken)
    {
        oCancellationToken.ThrowIfCancellationRequested();
        if (Directory.Exists(sSource))
        {
            foreach (string sEntry in Directory.EnumerateFileSystemEntries(sSource))
            {
                string sChildName = sEntryName + "/" + Path.GetFileName(sEntry);
                await AddZipPathAsync(oZip, sEntry, sChildName, iTotalItems, getDone, setDone, oProgress, oCancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (!File.Exists(sSource))
        {
            return;
        }

        ZipArchiveEntry oEntry = oZip.CreateEntry(sEntryName.Replace('\\', '/'), CompressionLevel.Fastest);
        await using Stream oEntryStream = oEntry.Open();
        await using FileStream oInput = new(sSource, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        await oInput.CopyToAsync(oEntryStream, 64 * 1024, oCancellationToken).ConfigureAwait(false);
        int iDone = getDone() + 1;
        setDone(iDone);
        ReportProgress(oProgress, iTotalItems == 0 ? null : iDone * 100d / iTotalItems, null, null, iDone, iTotalItems, $"正在打包 {Path.GetFileName(sSource)}");
    }

    private async Task AddTarPathAsync(
        TarWriter oWriter,
        string sSource,
        string sEntryName,
        int iTotalItems,
        Func<int> getDone,
        Action<int> setDone,
        IProgress<FileTaskProgress> oProgress,
        CancellationToken oCancellationToken)
    {
        oCancellationToken.ThrowIfCancellationRequested();
        if (Directory.Exists(sSource))
        {
            oWriter.WriteEntry(new PaxTarEntry(TarEntryType.Directory, sEntryName.Replace('\\', '/')));
            foreach (string sEntry in Directory.EnumerateFileSystemEntries(sSource))
            {
                string sChildName = sEntryName + "/" + Path.GetFileName(sEntry);
                await AddTarPathAsync(oWriter, sEntry, sChildName, iTotalItems, getDone, setDone, oProgress, oCancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (!File.Exists(sSource))
        {
            return;
        }

        oWriter.WriteEntry(sSource, sEntryName.Replace('\\', '/'));
        int iDone = getDone() + 1;
        setDone(iDone);
        ReportProgress(oProgress, iTotalItems == 0 ? null : iDone * 100d / iTotalItems, null, null, iDone, iTotalItems, $"正在打包 {Path.GetFileName(sSource)}");
        await Task.CompletedTask;
    }

    private async Task CommitExtractedAsync(
        string sContentRoot,
        string sDestination,
        bool bOverwrite,
        CancellationToken oCancellationToken)
    {
        if (!Directory.Exists(sDestination))
        {
            Directory.CreateDirectory(sDestination);
        }

        List<CommitItem> lstCommit = new();
        try
        {
            foreach (string sEntry in Directory.EnumerateFileSystemEntries(sContentRoot))
            {
                oCancellationToken.ThrowIfCancellationRequested();
                string sTarget = Path.Combine(sDestination, Path.GetFileName(sEntry));
                CommitItem oItem = new(sEntry, sTarget, null);
                if (File.Exists(sTarget) || Directory.Exists(sTarget))
                {
                    if (!bOverwrite)
                    {
                        throw new InvalidOperationException($"目标已存在：{Path.GetFileName(sTarget)}");
                    }

                    string sBackup = sTarget + $".dashboard-backup-{Guid.NewGuid():N}";
                    if (Directory.Exists(sTarget))
                    {
                        Directory.Move(sTarget, sBackup);
                    }
                    else
                    {
                        File.Move(sTarget, sBackup);
                    }

                    oItem.Backup = sBackup;
                }

                lstCommit.Add(oItem);
                if (Directory.Exists(oItem.Temp))
                {
                    Directory.Move(oItem.Temp, oItem.Target);
                }
                else
                {
                    File.Move(oItem.Temp, oItem.Target);
                }
            }

            foreach (CommitItem oItem in lstCommit)
            {
                if (oItem.Backup != null)
                {
                    if (Directory.Exists(oItem.Backup))
                    {
                        Directory.Delete(oItem.Backup, recursive: true);
                    }
                    else if (File.Exists(oItem.Backup))
                    {
                        File.Delete(oItem.Backup);
                    }
                }
            }

            await Task.CompletedTask;
        }
        catch
        {
            foreach (CommitItem oItem in lstCommit)
            {
                try
                {
                    if (Directory.Exists(oItem.Target) && oItem.Backup == null)
                    {
                        Directory.Delete(oItem.Target, recursive: true);
                    }
                    else if (File.Exists(oItem.Target) && oItem.Backup == null)
                    {
                        File.Delete(oItem.Target);
                    }

                    if (oItem.Backup != null)
                    {
                        if (Directory.Exists(oItem.Target))
                        {
                            Directory.Delete(oItem.Target, recursive: true);
                        }
                        else if (File.Exists(oItem.Target))
                        {
                            File.Delete(oItem.Target);
                        }

                        if (Directory.Exists(oItem.Backup))
                        {
                            Directory.Move(oItem.Backup, oItem.Target);
                        }
                        else if (File.Exists(oItem.Backup))
                        {
                            File.Move(oItem.Backup, oItem.Target);
                        }
                    }
                }
                catch
                {
                    // ignored
                }
            }

            throw;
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

    private static List<string> NormalizeSourcePaths(IEnumerable<string>? lstPaths)
    {
        List<string> lstResult = new();
        foreach (string sPath in lstPaths ?? Enumerable.Empty<string>())
        {
            if (TryNormalizeExistingPathStatic(sPath, out string sFull) && !lstResult.Contains(sFull, StringComparer.OrdinalIgnoreCase))
            {
                lstResult.Add(sFull);
            }
        }

        return lstResult;
    }

    private static bool TryNormalizeDirectoryPath(string? sPath, out string sFull, out string? sError, bool bCreate = false)
    {
        sFull = string.Empty;
        sError = null;
        if (string.IsNullOrWhiteSpace(sPath) || sPath.Contains('\0'))
        {
            sError = "缺少目录路径";
            return false;
        }

        try
        {
            sFull = Path.GetFullPath(sPath.Trim());
        }
        catch (Exception oException)
        {
            sError = "目录路径无效：" + oException.Message;
            return false;
        }

        if (!Directory.Exists(sFull))
        {
            if (!bCreate)
            {
                sError = "目标目录不存在";
                return false;
            }

            try
            {
                Directory.CreateDirectory(sFull);
            }
            catch (Exception oException)
            {
                sError = "无法创建目录：" + oException.Message;
                return false;
            }
        }

        return true;
    }

    private static bool TryNormalizeExistingPathStatic(string? sPath, out string sFull)
    {
        sFull = string.Empty;
        if (string.IsNullOrWhiteSpace(sPath) || sPath.Contains('\0'))
        {
            return false;
        }

        try
        {
            sFull = Path.GetFullPath(sPath.Trim());
            return File.Exists(sFull) || Directory.Exists(sFull);
        }
        catch
        {
            return false;
        }
    }

    private static long EstimateSize(string sPath)
    {
        try
        {
            if (File.Exists(sPath))
            {
                return new FileInfo(sPath).Length;
            }

            if (!Directory.Exists(sPath))
            {
                return 0;
            }

            long lTotal = 0;
            foreach (string sEntry in Directory.EnumerateFiles(sPath, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }))
            {
                try
                {
                    lTotal += new FileInfo(sEntry).Length;
                }
                catch
                {
                    // ignored
                }
            }

            return lTotal;
        }
        catch
        {
            return 0;
        }
    }

    private static int CountItems(string sPath)
    {
        try
        {
            if (File.Exists(sPath))
            {
                return 1;
            }

            if (!Directory.Exists(sPath))
            {
                return 0;
            }

            return Directory.EnumerateFiles(sPath, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).Count();
        }
        catch
        {
            return 1;
        }
    }

    private static string NormalizeArchiveFormat(string? sFormat)
    {
        string sValue = (sFormat ?? string.Empty).Trim().ToLowerInvariant();
        return sValue switch
        {
            "tar" => "tar",
            "tar.gz" or "tgz" => "tar.gz",
            _ => "zip"
        };
    }

    private static string NormalizeArchiveName(string? sName, string sFormat)
    {
        string sValue = Path.GetFileName((sName ?? string.Empty).Trim());
        if (string.IsNullOrWhiteSpace(sValue) || sValue is "." or ".." ||
            sValue.Contains('/') || sValue.Contains('\\') || sValue.Contains('\0'))
        {
            sValue = $"archive-{DateTime.Now:yyyyMMdd-HHmmss}";
        }

        if (sFormat == "zip" && !sValue.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            sValue += ".zip";
        }
        else if (sFormat == "tar" && !sValue.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
        {
            sValue += ".tar";
        }
        else if (sFormat == "tar.gz" &&
                 !sValue.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) &&
                 !sValue.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            sValue += ".tar.gz";
        }

        return sValue;
    }

    private static string? DetectArchiveFormat(string sName)
    {
        if (sName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
            sName.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            return "tar.gz";
        }

        if (sName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return "zip";
        }

        if (sName.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
        {
            return "tar";
        }

        return null;
    }

    private static void ReportProgress(
        IProgress<FileTaskProgress> oProgress,
        double? dProgress,
        long? lBytesDone,
        long? lBytesTotal,
        int? iItemsDone,
        int? iItemsTotal,
        string? sMessage)
    {
        oProgress.Report(new FileTaskProgress
        {
            Progress = dProgress,
            BytesDone = lBytesDone,
            BytesTotal = lBytesTotal,
            ItemsDone = iItemsDone,
            ItemsTotal = iItemsTotal,
            Message = sMessage
        });
    }

    private static void CleanupStagingFiles(IEnumerable<StagedUploadFile> lstFiles)
    {
        foreach (StagedUploadFile oFile in lstFiles)
        {
            try
            {
                if (File.Exists(oFile.TempPath))
                {
                    File.Delete(oFile.TempPath);
                }
            }
            catch
            {
                // ignored
            }
        }
    }

    private sealed class CopyState
    {
        public long DoneBytes { get; set; }
        public int DoneItems { get; set; }
    }

    private sealed class CommitItem
    {
        public CommitItem(string sTemp, string sTarget, string? sBackup)
        {
            Temp = sTemp;
            Target = sTarget;
            Backup = sBackup;
        }

        public string Temp { get; }
        public string Target { get; }
        public string? Backup { get; set; }
    }

    private sealed record LinuxAttributes(string Owner, string Group, string Mode);
}
