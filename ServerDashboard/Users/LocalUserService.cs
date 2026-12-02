using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerDashboard.Logging;
using ServerDashboard.Services;

namespace ServerDashboard.Users;

public sealed class LocalUserInfo
{
    public string Name { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public List<string> Groups { get; set; } = new();
    public string HomePath { get; set; } = string.Empty;
    public string Shell { get; set; } = string.Empty;
    public string LastLogin { get; set; } = string.Empty;
    public string Uid { get; set; } = string.Empty;
    public bool IsSudo { get; set; }
    public bool IsSystem { get; set; }
    public bool IsCurrent { get; set; }
}

public sealed class LocalGroupInfo
{
    public string Name { get; set; } = string.Empty;
    public string Gid { get; set; } = string.Empty;
    public List<string> Members { get; set; } = new();
    public bool IsSystem { get; set; }
}

public sealed class UserManagementResponse
{
    public DateTimeOffset RefreshedAt { get; set; }
    public List<LocalUserInfo> Users { get; set; } = new();
    public List<LocalGroupInfo> Groups { get; set; } = new();
    public string? Note { get; set; }
    public bool IsLinux { get; set; }
    public string SudoGroup { get; set; } = "sudo";
}

public sealed class UserMutationRequest
{
    public string UserName { get; set; } = string.Empty;
    public string? Password { get; set; }
    public string? ConfirmPassword { get; set; }
    public List<string>? Groups { get; set; }
    public string? HomePath { get; set; }
    public bool AllowSudo { get; set; }
}

public sealed class GroupMutationRequest
{
    public string GroupName { get; set; } = string.Empty;
    public string? NewName { get; set; }
    public List<string>? Members { get; set; }
}

/// <summary>本地用户与用户组管理；Linux 使用 passwd/group 文件与系统命令，Windows 使用 LocalAccounts 模块。</summary>
public sealed class LocalUserService
{
    private const int MaxUserNameLength = 32;
    private const int MaxPasswordLength = 128;
    private readonly AppLogger oLogger;
    private readonly CommandRunner oCommandRunner;

    public LocalUserService(AppLogger oLogger, CommandRunner oCommandRunner)
    {
        this.oLogger = oLogger;
        this.oCommandRunner = oCommandRunner;
    }

    public async Task<UserManagementResponse> GetAsync(CancellationToken oCancellationToken)
    {
        return OperatingSystem.IsWindows()
            ? await GetWindowsAsync(oCancellationToken).ConfigureAwait(false)
            : await GetLinuxAsync(oCancellationToken).ConfigureAwait(false);
    }

    public async Task<MutationOutcome> CreateUserAsync(UserMutationRequest oRequest, CancellationToken oCancellationToken)
    {
        string? sError = ValidateUserRequest(oRequest, bCreating: true);
        if (sError != null)
        {
            return MutationOutcome.Fail(sError);
        }

        return OperatingSystem.IsWindows()
            ? await CreateWindowsUserAsync(oRequest, oCancellationToken).ConfigureAwait(false)
            : await CreateLinuxUserAsync(oRequest, oCancellationToken).ConfigureAwait(false);
    }

    public async Task<MutationOutcome> UpdateUserAsync(string sOriginalName, UserMutationRequest oRequest, CancellationToken oCancellationToken)
    {
        string? sError = ValidateUserRequest(oRequest, bCreating: false);
        if (sError != null)
        {
            return MutationOutcome.Fail(sError);
        }

        return OperatingSystem.IsWindows()
            ? await UpdateWindowsUserAsync(sOriginalName, oRequest, oCancellationToken).ConfigureAwait(false)
            : await UpdateLinuxUserAsync(sOriginalName, oRequest, oCancellationToken).ConfigureAwait(false);
    }

    public async Task<MutationOutcome> DeleteUserAsync(string sUserName, bool bRemoveHome, CancellationToken oCancellationToken)
    {
        if (!IsSafeUserName(sUserName))
        {
            return MutationOutcome.Fail("用户名无效");
        }

        string sProtected = Environment.UserName;
        if (sUserName.Equals("root", StringComparison.OrdinalIgnoreCase) ||
            sUserName.Equals("Administrator", StringComparison.OrdinalIgnoreCase) ||
            sUserName.Equals("DefaultAccount", StringComparison.OrdinalIgnoreCase) ||
            sUserName.Equals("Guest", StringComparison.OrdinalIgnoreCase) ||
            sUserName.Equals("WDAGUtilityAccount", StringComparison.OrdinalIgnoreCase) ||
            sUserName.Equals(sProtected, StringComparison.OrdinalIgnoreCase))
        {
            return MutationOutcome.Fail("不能删除当前运行用户或系统内置管理员账户");
        }

        if (!OperatingSystem.IsWindows())
        {
            PasswdEntry? oEntry = ReadPasswd().FirstOrDefault(o => o.Name.Equals(sUserName, StringComparison.Ordinal));
            if (oEntry == null)
            {
                return MutationOutcome.Fail("用户不存在");
            }

            if (IsSystemUid(oEntry.Uid))
            {
                return MutationOutcome.Fail("不能删除系统用户（UID < 1000）");
            }
        }

        return OperatingSystem.IsWindows()
            ? await DeleteWindowsUserAsync(sUserName, bRemoveHome, oCancellationToken).ConfigureAwait(false)
            : await DeleteLinuxUserAsync(sUserName, bRemoveHome, oCancellationToken).ConfigureAwait(false);
    }

    public async Task<MutationOutcome> CreateGroupAsync(GroupMutationRequest oRequest, CancellationToken oCancellationToken)
    {
        string? sError = ValidateGroupRequest(oRequest, bCreating: true);
        if (sError != null)
        {
            return MutationOutcome.Fail(sError);
        }

        return OperatingSystem.IsWindows()
            ? await CreateWindowsGroupAsync(oRequest, oCancellationToken).ConfigureAwait(false)
            : await CreateLinuxGroupAsync(oRequest, oCancellationToken).ConfigureAwait(false);
    }

    public async Task<MutationOutcome> UpdateGroupAsync(string sOriginalName, GroupMutationRequest oRequest, CancellationToken oCancellationToken)
    {
        string? sError = ValidateGroupRequest(oRequest, bCreating: false);
        if (sError != null)
        {
            return MutationOutcome.Fail(sError);
        }

        if (IsProtectedGroup(sOriginalName))
        {
            return MutationOutcome.Fail("不能修改系统关键用户组");
        }

        return OperatingSystem.IsWindows()
            ? await UpdateWindowsGroupAsync(sOriginalName, oRequest, oCancellationToken).ConfigureAwait(false)
            : await UpdateLinuxGroupAsync(sOriginalName, oRequest, oCancellationToken).ConfigureAwait(false);
    }

    public async Task<MutationOutcome> DeleteGroupAsync(string sGroupName, CancellationToken oCancellationToken)
    {
        if (!IsSafeGroupName(sGroupName))
        {
            return MutationOutcome.Fail("组名无效");
        }

        if (IsProtectedGroup(sGroupName))
        {
            return MutationOutcome.Fail("不能删除系统关键用户组");
        }

        if (!OperatingSystem.IsWindows())
        {
            GroupEntry? oGroup = ReadGroups().FirstOrDefault(o => o.Name == sGroupName);
            if (oGroup != null && IsSystemGid(oGroup.Gid))
            {
                return MutationOutcome.Fail("不能删除系统用户组（GID < 1000）");
            }
        }

        return OperatingSystem.IsWindows()
            ? await DeleteWindowsGroupAsync(sGroupName, oCancellationToken).ConfigureAwait(false)
            : await DeleteLinuxGroupAsync(sGroupName, oCancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ Linux

    private async Task<UserManagementResponse> GetLinuxAsync(CancellationToken oCancellationToken)
    {
        List<PasswdEntry> lstPasswd = ReadPasswd();
        List<GroupEntry> lstGroup = ReadGroups();
        Dictionary<string, string> dictLastLogin = await ReadLastLogAsync(oCancellationToken).ConfigureAwait(false);
        string sSudoGroup = lstGroup.Any(o => o.Name == "sudo") ? "sudo" : "wheel";
        Dictionary<string, string> dictPrimary = lstGroup
            .GroupBy(o => o.Gid)
            .ToDictionary(o => o.Key, o => o.First().Name, StringComparer.Ordinal);
        Dictionary<string, List<string>> dictMembers = new(StringComparer.Ordinal);
        foreach (GroupEntry oGroup in lstGroup)
        {
            dictMembers[oGroup.Name] = new List<string>(oGroup.Members);
        }

        foreach (PasswdEntry oUser in lstPasswd)
        {
            if (dictPrimary.TryGetValue(oUser.Gid, out string? sPrimary) &&
                dictMembers.TryGetValue(sPrimary, out List<string>? lstMembers) &&
                !lstMembers.Contains(oUser.Name, StringComparer.Ordinal))
            {
                lstMembers.Add(oUser.Name);
            }
        }

        List<LocalUserInfo> lstUsers = new();
        string sCurrent = Environment.UserName;
        foreach (PasswdEntry oUser in lstPasswd)
        {
            List<string> lstGroups = new();
            if (dictPrimary.TryGetValue(oUser.Gid, out string? sPrimaryName))
            {
                lstGroups.Add(sPrimaryName);
            }

            foreach ((string sGroupName, List<string> lstGroupMembers) in dictMembers)
            {
                if (!lstGroups.Contains(sGroupName, StringComparer.Ordinal) &&
                    lstGroupMembers.Contains(oUser.Name, StringComparer.Ordinal))
                {
                    lstGroups.Add(sGroupName);
                }
            }

            lstUsers.Add(new LocalUserInfo
            {
                Name = oUser.Name,
                FullName = oUser.Gecos,
                Groups = lstGroups,
                HomePath = oUser.Home,
                Shell = oUser.Shell,
                LastLogin = dictLastLogin.TryGetValue(oUser.Name, out string? sLast) ? sLast : "—",
                Uid = oUser.Uid,
                IsSudo = lstGroups.Contains(sSudoGroup, StringComparer.OrdinalIgnoreCase),
                IsSystem = IsSystemUid(oUser.Uid),
                IsCurrent = oUser.Name.Equals(sCurrent, StringComparison.Ordinal)
            });
        }

        List<LocalGroupInfo> lstGroupsResult = lstGroup
            .Select(o => new LocalGroupInfo
            {
                Name = o.Name,
                Gid = o.Gid,
                Members = dictMembers.TryGetValue(o.Name, out List<string>? lstMembers) ? lstMembers : new List<string>(),
                IsSystem = IsSystemGid(o.Gid) || IsProtectedGroup(o.Name)
            })
            .OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new UserManagementResponse
        {
            RefreshedAt = DateTimeOffset.Now,
            Users = lstUsers.OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            Groups = lstGroupsResult,
            IsLinux = true,
            SudoGroup = sSudoGroup,
            Note = "Linux 用户来自 /etc/passwd 与 /etc/group；上次登录来自 lastlog。"
        };
    }

    private async Task<MutationOutcome> CreateLinuxUserAsync(UserMutationRequest oRequest, CancellationToken oCancellationToken)
    {
        string sUser = oRequest.UserName.Trim();
        if (ReadPasswd().Any(o => o.Name.Equals(sUser, StringComparison.Ordinal)))
        {
            return MutationOutcome.Fail("用户已存在");
        }

        string sHome = (oRequest.HomePath ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(sHome))
        {
            sHome = "/home/" + sUser;
        }

        List<string> lstArgs = new() { "-m", "-U", "-s", "/bin/bash", "-d", sHome, sUser };
        CommandResult oCreate = await oCommandRunner.RunDirectAsync("useradd", lstArgs, oCancellationToken).ConfigureAwait(false);
        if (!oCreate.Success)
        {
            return MutationOutcome.Fail("创建用户失败", oCreate.Output);
        }

        MutationOutcome oPassword = await SetLinuxPasswordAsync(sUser, oRequest.Password!, oCancellationToken).ConfigureAwait(false);
        if (!oPassword.Success)
        {
            return oPassword;
        }

        List<string> lstExtraGroups = NormalizeGroups(oRequest.Groups)
            .Where(o => !o.Equals(sUser, StringComparison.Ordinal))
            .ToList();
        if (oRequest.AllowSudo)
        {
            string sSudo = ReadGroups().Any(o => o.Name == "sudo") ? "sudo" : "wheel";
            if (!lstExtraGroups.Contains(sSudo, StringComparer.Ordinal))
            {
                lstExtraGroups.Add(sSudo);
            }
        }

        MutationOutcome oGroups = await AddLinuxGroupsAsync(sUser, lstExtraGroups, oCancellationToken).ConfigureAwait(false);
        if (!oGroups.Success)
        {
            return oGroups;
        }

        MutationOutcome oHome = await PrepareLinuxHomeAsync(sUser, sHome, oCancellationToken).ConfigureAwait(false);
        return oHome.Success ? MutationOutcome.Ok("已创建用户", oCreate.Output + oPassword.Detail) : oHome;
    }

    private async Task<MutationOutcome> UpdateLinuxUserAsync(string sOriginalName, UserMutationRequest oRequest, CancellationToken oCancellationToken)
    {
        List<PasswdEntry> lstPasswd = ReadPasswd();
        PasswdEntry? oUser = lstPasswd.FirstOrDefault(o => o.Name.Equals(sOriginalName, StringComparison.Ordinal));
        if (oUser == null)
        {
            return MutationOutcome.Fail("用户不存在");
        }

        string sUser = oUser.Name;
        string sRequestedName = oRequest.UserName.Trim();
        bool bRenamed = !sUser.Equals(sRequestedName, StringComparison.Ordinal);
        if (bRenamed)
        {
            if (lstPasswd.Any(o => o.Name.Equals(sRequestedName, StringComparison.Ordinal)))
            {
                return MutationOutcome.Fail("目标用户名已存在");
            }

            CommandResult oRename = await oCommandRunner.RunDirectAsync(
                "usermod",
                new[] { "-l", sRequestedName, sUser },
                oCancellationToken).ConfigureAwait(false);
            if (!oRename.Success)
            {
                return MutationOutcome.Fail("修改用户名失败", oRename.Output);
            }

            sUser = sRequestedName;
            oUser = ReadPasswd().FirstOrDefault(o => o.Name.Equals(sUser, StringComparison.Ordinal)) ?? oUser;
        }

        if (!string.IsNullOrWhiteSpace(oRequest.Password))
        {
            MutationOutcome oPassword = await SetLinuxPasswordAsync(sUser, oRequest.Password, oCancellationToken).ConfigureAwait(false);
            if (!oPassword.Success)
            {
                return oPassword;
            }
        }

        List<string> lstGroups = NormalizeGroups(oRequest.Groups);
        if (oRequest.AllowSudo)
        {
            string sSudo = ReadGroups().Any(o => o.Name == "sudo") ? "sudo" : "wheel";
            if (!lstGroups.Contains(sSudo, StringComparer.Ordinal))
            {
                lstGroups.Add(sSudo);
            }
        }

        lstGroups = lstGroups
            .Where(o => !o.Equals(sUser, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        List<GroupEntry> lstAllGroups = ReadGroups();
        foreach (string sGroup in lstGroups)
        {
            if (!lstAllGroups.Any(o => o.Name == sGroup))
            {
                return MutationOutcome.Fail($"用户组不存在：{sGroup}");
            }
        }

        CommandResult oGroups = await oCommandRunner.RunDirectAsync(
            "usermod",
            new[] { "-G", string.Join(',', lstGroups), sUser },
            oCancellationToken).ConfigureAwait(false);
        if (!oGroups.Success)
        {
            return MutationOutcome.Fail("更新用户组失败", oGroups.Output);
        }

        string sNewHome = (oRequest.HomePath ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(sNewHome) &&
            !sNewHome.Equals(oUser.Home, StringComparison.Ordinal))
        {
            if (!IsSafeHomePath(sNewHome))
            {
                return MutationOutcome.Fail("用户目录路径无效");
            }

            await oCommandRunner.RunDirectAsync("killall", new[] { "-u", sUser }, oCancellationToken).ConfigureAwait(false);
            CommandResult oMove = await oCommandRunner.RunDirectAsync(
                "usermod",
                new[] { "-d", sNewHome, "-m", sUser },
                oCancellationToken).ConfigureAwait(false);
            if (!oMove.Success)
            {
                return MutationOutcome.Fail("迁移用户目录失败", oMove.Output);
            }

            MutationOutcome oHome = await PrepareLinuxHomeAsync(sUser, sNewHome, oCancellationToken).ConfigureAwait(false);
            if (!oHome.Success)
            {
                return oHome;
            }
        }

        return MutationOutcome.Ok(bRenamed ? $"已更新用户并改名为 {sUser}" : "已更新用户");
    }

    private async Task<MutationOutcome> DeleteLinuxUserAsync(string sUserName, bool bRemoveHome, CancellationToken oCancellationToken)
    {
        List<string> lstArgs = bRemoveHome
            ? new List<string> { "-r", sUserName }
            : new List<string> { sUserName };
        CommandResult oResult = await oCommandRunner.RunDirectAsync(
            "userdel",
            lstArgs,
            oCancellationToken).ConfigureAwait(false);
        return oResult.Success
            ? MutationOutcome.Ok(bRemoveHome ? "已删除用户及其用户目录" : "已删除用户，用户目录已保留", oResult.Output)
            : MutationOutcome.Fail("删除用户失败", oResult.Output);
    }

    private async Task<MutationOutcome> SetLinuxPasswordAsync(string sUser, string sPassword, CancellationToken oCancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sPassword) || sPassword.Length > MaxPasswordLength ||
            sPassword.Contains('\n') || sPassword.Contains('\r') || sPassword.Contains(':'))
        {
            return MutationOutcome.Fail("密码无效或包含不支持的字符");
        }

        CommandResult oResult = await oCommandRunner.RunDirectWithInputAsync(
            "chpasswd",
            Array.Empty<string>(),
            $"{sUser}:{sPassword}\n",
            oCancellationToken).ConfigureAwait(false);
        return oResult.Success
            ? MutationOutcome.Ok("密码已更新")
            : MutationOutcome.Fail("设置密码失败", oResult.Output);
    }

    private async Task<MutationOutcome> AddLinuxGroupsAsync(string sUser, List<string> lstGroups, CancellationToken oCancellationToken)
    {
        List<GroupEntry> lstAll = ReadGroups();
        foreach (string sGroup in lstGroups.Distinct(StringComparer.Ordinal))
        {
            if (!lstAll.Any(o => o.Name == sGroup))
            {
                return MutationOutcome.Fail($"用户组不存在：{sGroup}");
            }

            CommandResult oResult = await oCommandRunner.RunDirectAsync(
                "usermod",
                new[] { "-aG", sGroup, sUser },
                oCancellationToken).ConfigureAwait(false);
            if (!oResult.Success)
            {
                return MutationOutcome.Fail($"加入用户组 {sGroup} 失败", oResult.Output);
            }
        }

        return MutationOutcome.Ok("用户组已更新");
    }

    private async Task<MutationOutcome> PrepareLinuxHomeAsync(string sUser, string sHome, CancellationToken oCancellationToken)
    {
        if (!IsSafeHomePath(sHome))
        {
            return MutationOutcome.Fail("用户目录路径无效");
        }

        Directory.CreateDirectory(sHome);
        CommandResult oOwner = await oCommandRunner.RunDirectAsync(
            "chown",
            new[] { "-R", $"{sUser}:{sUser}", sHome },
            oCancellationToken).ConfigureAwait(false);
        if (!oOwner.Success)
        {
            return MutationOutcome.Fail("设置用户目录所有者失败", oOwner.Output);
        }

        CommandResult oMode = await oCommandRunner.RunDirectAsync(
            "chmod",
            new[] { "750", sHome },
            oCancellationToken).ConfigureAwait(false);
        return oMode.Success
            ? MutationOutcome.Ok("用户目录权限已设置")
            : MutationOutcome.Fail("设置用户目录权限失败", oMode.Output);
    }

    private async Task<MutationOutcome> CreateLinuxGroupAsync(GroupMutationRequest oRequest, CancellationToken oCancellationToken)
    {
        string sGroup = oRequest.GroupName.Trim();
        if (ReadGroups().Any(o => o.Name == sGroup))
        {
            return MutationOutcome.Fail("用户组已存在");
        }

        CommandResult oResult = await oCommandRunner.RunDirectAsync("groupadd", new[] { sGroup }, oCancellationToken).ConfigureAwait(false);
        if (!oResult.Success)
        {
            return MutationOutcome.Fail("创建用户组失败", oResult.Output);
        }

        return await SetLinuxGroupMembersAsync(sGroup, oRequest.Members, oCancellationToken).ConfigureAwait(false);
    }

    private async Task<MutationOutcome> UpdateLinuxGroupAsync(string sOriginalName, GroupMutationRequest oRequest, CancellationToken oCancellationToken)
    {
        if (IsProtectedGroup(sOriginalName))
        {
            return MutationOutcome.Fail("不能修改系统关键用户组");
        }

        List<GroupEntry> lstGroups = ReadGroups();
        if (!lstGroups.Any(o => o.Name == sOriginalName))
        {
            return MutationOutcome.Fail("用户组不存在");
        }

        string sNewName = string.IsNullOrWhiteSpace(oRequest.NewName) ? sOriginalName : oRequest.NewName.Trim();
        if (sNewName != sOriginalName)
        {
            if (lstGroups.Any(o => o.Name == sNewName))
            {
                return MutationOutcome.Fail("目标用户组已存在");
            }

            CommandResult oRename = await oCommandRunner.RunDirectAsync(
                "groupmod",
                new[] { "-n", sNewName, sOriginalName },
                oCancellationToken).ConfigureAwait(false);
            if (!oRename.Success)
            {
                return MutationOutcome.Fail("重命名用户组失败", oRename.Output);
            }
        }

        return await SetLinuxGroupMembersAsync(sNewName, oRequest.Members, oCancellationToken).ConfigureAwait(false);
    }

    private async Task<MutationOutcome> SetLinuxGroupMembersAsync(string sGroup, List<string>? lstDesired, CancellationToken oCancellationToken)
    {
        HashSet<string> setDesired = new(NormalizeGroups(lstDesired), StringComparer.Ordinal);
        HashSet<string> setExistingUsers = ReadPasswd().Select(o => o.Name).ToHashSet(StringComparer.Ordinal);
        foreach (string sUser in setDesired)
        {
            if (!setExistingUsers.Contains(sUser))
            {
                return MutationOutcome.Fail($"用户不存在：{sUser}");
            }
        }

        GroupEntry? oGroup = ReadGroups().FirstOrDefault(o => o.Name == sGroup);
        HashSet<string> setPrimary = oGroup == null
            ? new HashSet<string>(StringComparer.Ordinal)
            : ReadPasswd()
                .Where(o => o.Gid == oGroup.Gid)
                .Select(o => o.Name)
                .ToHashSet(StringComparer.Ordinal);
        setDesired.ExceptWith(setPrimary);
        HashSet<string> setCurrent = (oGroup?.Members.ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal));
        setCurrent.ExceptWith(setPrimary);
        foreach (string sUser in setDesired.Except(setCurrent))
        {
            CommandResult oAdd = await oCommandRunner.RunDirectAsync(
                "gpasswd",
                new[] { "-a", sUser, sGroup },
                oCancellationToken).ConfigureAwait(false);
            if (!oAdd.Success)
            {
                return MutationOutcome.Fail($"添加组内用户 {sUser} 失败", oAdd.Output);
            }
        }

        foreach (string sUser in setCurrent.Except(setDesired))
        {
            CommandResult oRemove = await oCommandRunner.RunDirectAsync(
                "gpasswd",
                new[] { "-d", sUser, sGroup },
                oCancellationToken).ConfigureAwait(false);
            if (!oRemove.Success)
            {
                return MutationOutcome.Fail($"移除组内用户 {sUser} 失败", oRemove.Output);
            }
        }

        return MutationOutcome.Ok("用户组已更新");
    }

    private async Task<MutationOutcome> DeleteLinuxGroupAsync(string sGroupName, CancellationToken oCancellationToken)
    {
        CommandResult oResult = await oCommandRunner.RunDirectAsync(
            "groupdel",
            new[] { sGroupName },
            oCancellationToken).ConfigureAwait(false);
        return oResult.Success
            ? MutationOutcome.Ok("已删除用户组")
            : MutationOutcome.Fail("删除用户组失败", oResult.Output);
    }

    private async Task<Dictionary<string, string>> ReadLastLogAsync(CancellationToken oCancellationToken)
    {
        Dictionary<string, string> dict = new(StringComparer.Ordinal);
        try
        {
            using CancellationTokenSource oCts = CancellationTokenSource.CreateLinkedTokenSource(oCancellationToken);
            oCts.CancelAfter(TimeSpan.FromSeconds(8));
            CommandResult oResult = await oCommandRunner.RunDirectAsync(
                "lastlog",
                new[] { "-b", "0" },
                oCts.Token).ConfigureAwait(false);
            if (!oResult.Success)
            {
                return dict;
            }

            foreach (string sLine in oResult.Output.Split('\n').Skip(1))
            {
                string sTrimmed = sLine.TrimEnd();
                if (string.IsNullOrWhiteSpace(sTrimmed))
                {
                    continue;
                }

                string sUser = sTrimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(sUser) || sUser == "Username")
                {
                    continue;
                }

                Match oMatch = Regex.Match(
                    sTrimmed,
                    @"((Mon|Tue|Wed|Thu|Fri|Sat|Sun)\s+\w{3}\s+\d{1,2}\s+\d{2}:\d{2}:\d{2}(?:\s+[+-]\d{4})?\s+\d{4})",
                    RegexOptions.CultureInvariant);
                dict[sUser] = oMatch.Success ? oMatch.Groups[1].Value : "—";
            }
        }
        catch (Exception oException)
        {
            oLogger.Info($"lastlog 不可用：{oException.Message}");
        }

        return dict;
    }

    private static List<PasswdEntry> ReadPasswd()
    {
        List<PasswdEntry> lst = new();
        foreach (string sLine in File.ReadLines("/etc/passwd"))
        {
            string[] arr = sLine.Split(':');
            if (arr.Length >= 7)
            {
                // GECOS 可包含逗号分隔的附加字段（如 ,,,）；只取全名字段，避免页面出现 ",,,"。
                string sFullName = arr[4].Split(',')[0].Trim();
                lst.Add(new PasswdEntry(arr[0], arr[2], arr[3], sFullName, arr[5], arr[6]));
            }
        }

        return lst;
    }

    private static List<GroupEntry> ReadGroups()
    {
        List<GroupEntry> lst = new();
        foreach (string sLine in File.ReadLines("/etc/group"))
        {
            string[] arr = sLine.Split(':');
            if (arr.Length >= 4)
            {
                lst.Add(new GroupEntry(
                    arr[0],
                    arr[2],
                    arr[3].Split(',', StringSplitOptions.RemoveEmptyEntries).ToList()));
            }
        }

        return lst;
    }

    private static bool IsSystemUid(string sUid)
    {
        return int.TryParse(sUid, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iUid) && iUid < 1000;
    }

    private static bool IsSystemGid(string sGid)
    {
        return int.TryParse(sGid, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iGid) && iGid < 1000;
    }

    private static bool IsProtectedGroup(string sGroup)
    {
        return sGroup.Equals("root", StringComparison.OrdinalIgnoreCase) ||
               sGroup.Equals("sudo", StringComparison.OrdinalIgnoreCase) ||
               sGroup.Equals("wheel", StringComparison.OrdinalIgnoreCase) ||
               sGroup.Equals("users", StringComparison.OrdinalIgnoreCase) ||
               sGroup.Equals("docker", StringComparison.OrdinalIgnoreCase) ||
               sGroup.Equals("Administrators", StringComparison.OrdinalIgnoreCase) ||
               sGroup.Equals("Users", StringComparison.OrdinalIgnoreCase) ||
               sGroup.Equals("Guests", StringComparison.OrdinalIgnoreCase) ||
               sGroup.Equals("Backup Operators", StringComparison.OrdinalIgnoreCase) ||
               sGroup.Equals("Remote Desktop Users", StringComparison.OrdinalIgnoreCase) ||
               sGroup.Equals("System Managed Accounts Group", StringComparison.OrdinalIgnoreCase) ||
               sGroup.Equals("IIS_IUSRS", StringComparison.OrdinalIgnoreCase) ||
               sGroup.Equals("Hyper-V Administrators", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> NormalizeGroups(IEnumerable<string>? lstGroups)
    {
        return (lstGroups ?? Enumerable.Empty<string>())
            .Select(o => o.Trim())
            .Where(o => !string.IsNullOrWhiteSpace(o))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsSafeHomePath(string sPath)
    {
        if (string.IsNullOrWhiteSpace(sPath) || sPath.Length > 512 || sPath.Contains('\0') || !Path.IsPathRooted(sPath))
        {
            return false;
        }

        string sFull = Path.GetFullPath(sPath);
        return sFull != "/" &&
               sFull != "/root" &&
               sFull != "/etc" &&
               sFull != "/usr" &&
               sFull != "/bin" &&
               sFull != "/sbin" &&
               sFull != "/lib" &&
               sFull != "/boot" &&
               sFull != "/dev" &&
               sFull != "/proc" &&
               sFull != "/sys";
    }

    private static string? ValidateUserRequest(UserMutationRequest oRequest, bool bCreating)
    {
        if (!IsSafeUserName(oRequest.UserName))
        {
            return "用户名无效，仅允许字母、数字、下划线、短横线和点";
        }

        if (bCreating && string.IsNullOrWhiteSpace(oRequest.Password))
        {
            return "请输入密码";
        }

        if (!string.IsNullOrWhiteSpace(oRequest.Password))
        {
            if (oRequest.Password.Length < 4 || oRequest.Password.Length > MaxPasswordLength)
            {
                return $"密码长度需为 4-{MaxPasswordLength} 个字符";
            }

            if (oRequest.Password.Contains('\r') || oRequest.Password.Contains('\n') || oRequest.Password.Contains('\0'))
            {
                return "密码不能包含换行或空字符";
            }

            if (bCreating && !string.Equals(oRequest.Password, oRequest.ConfirmPassword, StringComparison.Ordinal))
            {
                return "两次输入的密码不一致";
            }
        }

        if (!OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(oRequest.HomePath))
        {
            if (!IsSafeHomePath(oRequest.HomePath.Trim()))
            {
                return "用户目录必须是绝对路径，且不能指向系统关键目录";
            }
        }

        return null;
    }

    private static string? ValidateGroupRequest(GroupMutationRequest oRequest, bool bCreating)
    {
        if (!IsSafeGroupName(oRequest.GroupName))
        {
            return "组名无效，仅允许字母、数字、下划线、短横线和点";
        }

        if (!string.IsNullOrWhiteSpace(oRequest.NewName) && !IsSafeGroupName(oRequest.NewName.Trim()))
        {
            return "新组名无效";
        }

        return null;
    }

    private static bool IsSafeUserName(string sName)
    {
        if (string.IsNullOrWhiteSpace(sName) || sName.Length > MaxUserNameLength || sName is "." or "..")
        {
            return false;
        }

        return Regex.IsMatch(sName, @"^[A-Za-z_][A-Za-z0-9_.-]*$", RegexOptions.CultureInvariant);
    }

    private static bool IsSafeGroupName(string sName)
    {
        if (string.IsNullOrWhiteSpace(sName) || sName.Length > MaxUserNameLength || sName is "." or "..")
        {
            return false;
        }

        return Regex.IsMatch(sName, @"^[A-Za-z_][A-Za-z0-9_.-]*$", RegexOptions.CultureInvariant);
    }

    private sealed record PasswdEntry(string Name, string Uid, string Gid, string Gecos, string Home, string Shell);
    private sealed record GroupEntry(string Name, string Gid, List<string> Members);

    // ------------------------------------------------------------------ Windows

    private async Task<UserManagementResponse> GetWindowsAsync(CancellationToken oCancellationToken)
    {
        const string sScript = """
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$ErrorActionPreference = 'SilentlyContinue'
$profiles = @{}
Get-CimInstance Win32_NetworkLoginProfile | ForEach-Object {
    if ($_.Name) { $profiles[[string]$_.Name] = if ($_.LastLogon) { ([datetime]$_.LastLogon).ToString('yyyy-MM-dd HH:mm') } else { '—' } }
}
$groups = @{}
$groupList = @()
foreach ($g in (Get-LocalGroup)) {
    $members = @(Get-LocalGroupMember -Group $g.Name | ForEach-Object { ($_.Name -split '\\')[-1] })
    $groups[$g.Name] = $members
    $groupList += [pscustomobject]@{ Name = [string]$g.Name; Gid = [string]$g.SID; Members = $members; IsSystem = $false }
}
$users = @()
foreach ($u in (Get-LocalUser)) {
    $userGroups = @($groups.Keys | Where-Object { $groups[$_] -contains $u.Name })
    $homePath = Join-Path $env:SystemDrive ('Users\' + $u.Name)
    $last = if ($profiles.ContainsKey($u.Name)) { $profiles[$u.Name] } else { '—' }
    $users += [pscustomobject]@{
        Name = [string]$u.Name
        FullName = [string]$u.FullName
        Groups = $userGroups
        HomePath = if (Test-Path $homePath) { $homePath } else { '' }
        Shell = ''
        LastLogin = [string]$last
        Uid = [string]$u.SID
        IsSudo = $false
        IsSystem = @('Administrator','DefaultAccount','Guest','WDAGUtilityAccount') -contains $u.Name
        IsCurrent = $u.Name -eq $env:USERNAME
    }
}
[pscustomobject]@{ Users = $users; Groups = $groupList } | ConvertTo-Json -Depth 8 -Compress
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
            if (!oResult.Success || string.IsNullOrWhiteSpace(sJson))
            {
                return new UserManagementResponse
                {
                    RefreshedAt = DateTimeOffset.Now,
                    Note = "读取 Windows 用户列表失败：" + oResult.Output,
                    IsLinux = false
                };
            }

            UserManagementResponse oResponse = new()
            {
                RefreshedAt = DateTimeOffset.Now,
                IsLinux = false,
                Note = "Windows 用户来自 LocalAccounts 模块；上次登录来自登录配置文件。"
            };
            using JsonDocument oDocument = JsonDocument.Parse(sJson);
            if (oDocument.RootElement.TryGetProperty("Users", out JsonElement oUsers))
            {
                foreach (JsonElement oItem in oUsers.EnumerateArray())
                {
                    List<string> lstGroups = new();
                    if (oItem.TryGetProperty("Groups", out JsonElement oGroups) && oGroups.ValueKind == JsonValueKind.Array)
                    {
                        lstGroups.AddRange(oGroups.EnumerateArray().Select(o => o.GetString() ?? string.Empty).Where(o => o.Length > 0));
                    }

                    oResponse.Users.Add(new LocalUserInfo
                    {
                        Name = GetString(oItem, "Name"),
                        FullName = GetString(oItem, "FullName"),
                        Groups = lstGroups,
                        HomePath = GetString(oItem, "HomePath"),
                        LastLogin = GetString(oItem, "LastLogin"),
                        Uid = GetString(oItem, "Uid"),
                        IsSudo = false,
                        IsSystem = oItem.TryGetProperty("IsSystem", out JsonElement oSys) && oSys.ValueKind == JsonValueKind.True,
                        IsCurrent = oItem.TryGetProperty("IsCurrent", out JsonElement oCur) && oCur.ValueKind == JsonValueKind.True
                    });
                }
            }

            if (oDocument.RootElement.TryGetProperty("Groups", out JsonElement oGroupArray))
            {
                foreach (JsonElement oItem in oGroupArray.EnumerateArray())
                {
                    List<string> lstMembers = new();
                    if (oItem.TryGetProperty("Members", out JsonElement oMembers) && oMembers.ValueKind == JsonValueKind.Array)
                    {
                        lstMembers.AddRange(oMembers.EnumerateArray().Select(o => o.GetString() ?? string.Empty).Where(o => o.Length > 0));
                    }

                    string sGroupName = GetString(oItem, "Name");
                    string sGid = GetString(oItem, "Gid");
                    oResponse.Groups.Add(new LocalGroupInfo
                    {
                        Name = sGroupName,
                        Gid = sGid,
                        Members = lstMembers,
                        IsSystem = IsProtectedGroup(sGroupName) ||
                                   sGid.StartsWith("S-1-5-32-", StringComparison.OrdinalIgnoreCase)
                    });
                }
            }

            oResponse.Users.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            oResponse.Groups.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            return oResponse;
        }
        catch (Exception oException)
        {
            oLogger.Warn($"读取 Windows 用户列表失败：{oException.Message}");
            return new UserManagementResponse { RefreshedAt = DateTimeOffset.Now, Note = "读取 Windows 用户列表失败", IsLinux = false };
        }
    }

    private async Task<MutationOutcome> CreateWindowsUserAsync(UserMutationRequest oRequest, CancellationToken oCancellationToken)
    {
        string sUser = PsLiteral(oRequest.UserName.Trim());
        List<string> lstGroups = NormalizeGroups(oRequest.Groups);
        if (lstGroups.Count == 0)
        {
            lstGroups.Add("Users");
        }

        string sGroups = string.Join(",", lstGroups.Select(o => "'" + PsLiteral(o) + "'"));
        string sScript = $$"""
$ErrorActionPreference = 'Stop'
$pwdText = [Console]::In.ReadLine()
$secure = ConvertTo-SecureString $pwdText -AsPlainText -Force
New-LocalUser -Name '{{sUser}}' -Password $secure -PasswordNeverExpires -ErrorAction Stop
foreach ($g in @({{sGroups}})) {
    Add-LocalGroupMember -Group $g -Member '{{sUser}}' -ErrorAction SilentlyContinue
}
""";
        return await RunWindowsMutationAsync(sScript, oRequest.Password!, "已创建 Windows 用户", oCancellationToken).ConfigureAwait(false);
    }

    private async Task<MutationOutcome> UpdateWindowsUserAsync(string sOriginalName, UserMutationRequest oRequest, CancellationToken oCancellationToken)
    {
        string sRequestedName = oRequest.UserName.Trim();
        bool bRenamed = !sOriginalName.Equals(sRequestedName, StringComparison.OrdinalIgnoreCase);
        string sOld = PsLiteral(sOriginalName);
        string sUser = PsLiteral(sRequestedName);
        string sRenamePart = bRenamed
            ? $"Rename-LocalUser -Name '{sOld}' -NewName '{sUser}' -ErrorAction Stop"
            : string.Empty;
        List<string> lstGroups = NormalizeGroups(oRequest.Groups);
        if (lstGroups.Count == 0)
        {
            lstGroups.Add("Users");
        }

        string sGroups = string.Join(",", lstGroups.Select(o => "'" + PsLiteral(o) + "'"));
        string sPasswordPart = string.Empty;
        if (!string.IsNullOrWhiteSpace(oRequest.Password))
        {
            sPasswordPart = """
$pwdText = [Console]::In.ReadLine()
$secure = ConvertTo-SecureString $pwdText -AsPlainText -Force
Set-LocalUser -Name 'USER' -Password $secure -ErrorAction Stop
""".Replace("USER", sUser);
        }

        string sScript = $$"""
$ErrorActionPreference = 'Stop'
{{sRenamePart}}
{{sPasswordPart}}
$desired = @({{sGroups}})
foreach ($g in (Get-LocalGroup)) {
    $members = @(Get-LocalGroupMember -Group $g.Name -ErrorAction SilentlyContinue | ForEach-Object { ($_.Name -split '\\')[-1] })
    $has = $members -contains '{{sUser}}'
    $want = $desired -contains $g.Name
    if ($want -and -not $has) { Add-LocalGroupMember -Group $g.Name -Member '{{sUser}}' -ErrorAction SilentlyContinue }
    elseif (-not $want -and $has) { Remove-LocalGroupMember -Group $g.Name -Member '{{sUser}}' -ErrorAction SilentlyContinue }
}
""";
        MutationOutcome oResult = await RunWindowsMutationAsync(sScript, oRequest.Password, "已更新 Windows 用户", oCancellationToken).ConfigureAwait(false);
        if (oResult.Success && bRenamed)
        {
            oResult.Message = $"已更新 Windows 用户并改名为 {sRequestedName}";
        }

        return oResult;
    }

    private async Task<MutationOutcome> DeleteWindowsUserAsync(string sUserName, bool bRemoveHome, CancellationToken oCancellationToken)
    {
        string sScript = $"$ErrorActionPreference = 'Stop'; Remove-LocalUser -Name '{PsLiteral(sUserName)}' -ErrorAction Stop";
        CommandResult oResult = await oCommandRunner.RunDirectAsync(
            "powershell.exe",
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", sScript },
            oCancellationToken).ConfigureAwait(false);
        if (!oResult.Success)
        {
            return MutationOutcome.Fail("删除用户失败", oResult.Output);
        }

        if (bRemoveHome)
        {
            try
            {
                string sProfile = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System).Substring(0, 2) + "\\",
                    "Users",
                    sUserName);
                if (Directory.Exists(sProfile))
                {
                    Directory.Delete(sProfile, recursive: true);
                }

                return MutationOutcome.Ok("已删除用户及其用户目录", oResult.Output);
            }
            catch (Exception oException)
            {
                return MutationOutcome.Ok("已删除用户，但删除用户目录失败：" + oException.Message, oResult.Output);
            }
        }

        return MutationOutcome.Ok("已删除用户，用户目录已保留", oResult.Output);
    }

    private async Task<MutationOutcome> CreateWindowsGroupAsync(GroupMutationRequest oRequest, CancellationToken oCancellationToken)
    {
        string sGroup = PsLiteral(oRequest.GroupName.Trim());
        string sMembers = string.Join(",", NormalizeGroups(oRequest.Members).Select(o => "'" + PsLiteral(o) + "'"));
        string sScript = $$"""
$ErrorActionPreference = 'Stop'
New-LocalGroup -Name '{{sGroup}}' -ErrorAction Stop
foreach ($m in @({{sMembers}})) { Add-LocalGroupMember -Group '{{sGroup}}' -Member $m -ErrorAction SilentlyContinue }
""";
        CommandResult oResult = await oCommandRunner.RunDirectAsync(
            "powershell.exe",
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", sScript },
            oCancellationToken).ConfigureAwait(false);
        return oResult.Success ? MutationOutcome.Ok("已创建 Windows 用户组", oResult.Output) : MutationOutcome.Fail("创建用户组失败", oResult.Output);
    }

    private async Task<MutationOutcome> UpdateWindowsGroupAsync(string sOriginalName, GroupMutationRequest oRequest, CancellationToken oCancellationToken)
    {
        string sOld = PsLiteral(sOriginalName);
        string sNew = PsLiteral(string.IsNullOrWhiteSpace(oRequest.NewName) ? sOriginalName : oRequest.NewName.Trim());
        string sMembers = string.Join(",", NormalizeGroups(oRequest.Members).Select(o => "'" + PsLiteral(o) + "'"));
        string sScript = $$"""
$ErrorActionPreference = 'Stop'
if ('{{sOld}}' -ne '{{sNew}}') { Rename-LocalGroup -Name '{{sOld}}' -NewName '{{sNew}}' -ErrorAction Stop }
$desired = @({{sMembers}})
foreach ($g in (Get-LocalGroup)) {
    $members = @(Get-LocalGroupMember -Group $g.Name -ErrorAction SilentlyContinue | ForEach-Object { ($_.Name -split '\\')[-1] })
    foreach ($m in $desired) {
        if ($g.Name -eq '{{sNew}}' -and $members -notcontains $m) { Add-LocalGroupMember -Group '{{sNew}}' -Member $m -ErrorAction SilentlyContinue }
    }
    if ($g.Name -eq '{{sNew}}') {
        foreach ($m in $members) { if ($desired -notcontains $m) { Remove-LocalGroupMember -Group '{{sNew}}' -Member $m -ErrorAction SilentlyContinue } }
    }
}
""";
        CommandResult oResult = await oCommandRunner.RunDirectAsync(
            "powershell.exe",
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", sScript },
            oCancellationToken).ConfigureAwait(false);
        return oResult.Success ? MutationOutcome.Ok("已更新 Windows 用户组", oResult.Output) : MutationOutcome.Fail("更新用户组失败", oResult.Output);
    }

    private async Task<MutationOutcome> DeleteWindowsGroupAsync(string sGroupName, CancellationToken oCancellationToken)
    {
        string sScript = $"$ErrorActionPreference = 'Stop'; Remove-LocalGroup -Name '{PsLiteral(sGroupName)}' -ErrorAction Stop";
        CommandResult oResult = await oCommandRunner.RunDirectAsync(
            "powershell.exe",
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", sScript },
            oCancellationToken).ConfigureAwait(false);
        return oResult.Success ? MutationOutcome.Ok("已删除 Windows 用户组") : MutationOutcome.Fail("删除用户组失败", oResult.Output);
    }

    private async Task<MutationOutcome> RunWindowsMutationAsync(
        string sScript,
        string? sPassword,
        string sSuccessMessage,
        CancellationToken oCancellationToken)
    {
        CommandResult oResult = await oCommandRunner.RunDirectWithInputAsync(
            "powershell.exe",
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", sScript },
            (sPassword ?? string.Empty) + Environment.NewLine,
            oCancellationToken).ConfigureAwait(false);
        return oResult.Success
            ? MutationOutcome.Ok(sSuccessMessage, oResult.Output)
            : MutationOutcome.Fail("操作失败", oResult.Output);
    }

    private static string PsLiteral(string sValue)
    {
        return sValue.Replace("'", "''");
    }

    private static string? ExtractJson(string sOutput)
    {
        int iStart = sOutput.IndexOf('{');
        int iEnd = sOutput.LastIndexOf('}');
        return iStart >= 0 && iEnd > iStart ? sOutput[iStart..(iEnd + 1)] : null;
    }

    private static string GetString(JsonElement oElement, string sName)
    {
        return oElement.TryGetProperty(sName, out JsonElement oValue) && oValue.ValueKind == JsonValueKind.String
            ? oValue.GetString() ?? string.Empty
            : string.Empty;
    }
}

public sealed class MutationOutcome
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? Detail { get; set; }

    public static MutationOutcome Ok(string sMessage, string? sDetail = null) => new() { Success = true, Message = sMessage, Detail = sDetail };
    public static MutationOutcome Fail(string sMessage, string? sDetail = null) => new() { Success = false, Message = sMessage, Detail = sDetail };
}
