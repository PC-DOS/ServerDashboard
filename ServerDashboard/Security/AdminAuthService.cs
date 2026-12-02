using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using ServerDashboard.Logging;

namespace ServerDashboard.Security;

public enum AdminLoginStatus
{
    Success,
    InvalidPassword,
    TooManyAttempts,
    LockedOut
}

/// <summary>
/// 简单的管理员模式：AdminPass.txt 明文密码 + 服务端随机会话 Cookie。
/// 启动时读取程序目录下的 AdminPass.txt；文件不存在或为空时生成 8 位随机密码并写入。
/// </summary>
public sealed class AdminAuthService
{
    public const string CookieName = "ServerDashboardAdmin";
    public const string PasswordFileName = "AdminPass.txt";
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(8);

    private const int MaxFailedAttemptsPerMinute = 5;
    private const int LockoutFailureThreshold = 5;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(45);
    private const int MaxTrackedAddresses = 4096;
    private const int MaxPasswordFileBytes = 4096;
    private const int MaxPasswordLength = 256;

    private readonly AppLogger oLogger;
    private readonly ConcurrentDictionary<string, DateTimeOffset> dictSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LoginAttemptState> dictAttempts = new(StringComparer.Ordinal);
    private readonly object oAttemptLock = new();
    private readonly byte[] arrPasswordBytes;

    public AdminAuthService(AppLogger oLogger)
    {
        this.oLogger = oLogger;

        string sPrimaryPath = Path.Combine(AppPaths.BaseDirectory, PasswordFileName);
        string sFallbackPath = Path.Combine(AppPaths.DataDirectory, PasswordFileName);
        bool bPrimaryExists = File.Exists(sPrimaryPath);

        string? sLoadedPath = TryLoadPassword(sPrimaryPath, out byte[]? arrLoaded);
        if (arrLoaded == null && !bPrimaryExists)
        {
            sLoadedPath = TryLoadPassword(sFallbackPath, out arrLoaded);
        }

        if (arrLoaded != null)
        {
            arrPasswordBytes = arrLoaded;
            oLogger.Info($"已从 {sLoadedPath} 加载管理员密码");
            return;
        }

        string sPassword = GeneratePassword(8);
        arrPasswordBytes = Encoding.UTF8.GetBytes(sPassword);

        string? sWrittenPath = WritePasswordFile(sPrimaryPath, sPassword)
            ? sPrimaryPath
            : WritePasswordFile(sFallbackPath, sPassword)
                ? sFallbackPath
                : null;

        if (sWrittenPath != null)
        {
            oLogger.Warn($"未找到有效的 {PasswordFileName}，已生成新的 8 位随机管理员密码并写入：{sWrittenPath}");
        }
        else
        {
            oLogger.Error($"未找到有效的 {PasswordFileName}，且无法写入密码文件；管理员模式将不可用");
        }
    }

    public bool IsAdmin(HttpContext oContext)
    {
        string? sToken = oContext.Request.Cookies[CookieName];
        return ValidateSession(sToken);
    }

    public bool IsAdmin(HttpRequest oRequest)
    {
        return ValidateSession(oRequest.Cookies[CookieName]);
    }

    public AdminLoginStatus TryLogin(string? sPassword, string sIpAddress, out string? sToken, out int iRetryAfterSeconds)
    {
        sToken = null;
        iRetryAfterSeconds = 0;

        lock (oAttemptLock)
        {
            LoginAttemptState? oLockState = dictAttempts.TryGetValue(sIpAddress, out LoginAttemptState? oExisting)
                ? oExisting
                : null;
            oLockState?.Prune();
            if (oLockState?.LockedUntil is DateTimeOffset tsLockedUntil && tsLockedUntil > DateTimeOffset.UtcNow)
            {
                iRetryAfterSeconds = Math.Max(1, (int)Math.Ceiling((tsLockedUntil - DateTimeOffset.UtcNow).TotalSeconds));
                return AdminLoginStatus.LockedOut;
            }
        }

        if (IsRateLimited(sIpAddress))
        {
            return AdminLoginStatus.TooManyAttempts;
        }

        if (string.IsNullOrEmpty(sPassword) || !VerifyPassword(sPassword))
        {
            iRetryAfterSeconds = RecordFailure(sIpAddress);
            return iRetryAfterSeconds > 0 ? AdminLoginStatus.LockedOut : AdminLoginStatus.InvalidPassword;
        }

        ResetFailures(sIpAddress);
        sToken = CreateSession();
        return AdminLoginStatus.Success;
    }

    public bool ValidateSession(string? sToken)
    {
        if (string.IsNullOrWhiteSpace(sToken))
        {
            return false;
        }

        DateTimeOffset tsNow = DateTimeOffset.UtcNow;
        if (!dictSessions.TryGetValue(sToken, out DateTimeOffset tsExpires))
        {
            return false;
        }

        if (tsExpires <= tsNow)
        {
            dictSessions.TryRemove(sToken, out _);
            return false;
        }

        return true;
    }

    public void RevokeSession(string? sToken)
    {
        if (!string.IsNullOrWhiteSpace(sToken))
        {
            dictSessions.TryRemove(sToken, out _);
        }
    }

    public string GetCookieToken(HttpContext oContext)
    {
        return oContext.Request.Cookies[CookieName] ?? string.Empty;
    }

    public void PruneExpired()
    {
        DateTimeOffset tsNow = DateTimeOffset.UtcNow;
        foreach ((string sToken, DateTimeOffset tsExpires) in dictSessions)
        {
            if (tsExpires <= tsNow)
            {
                dictSessions.TryRemove(sToken, out _);
            }
        }
    }

    private string CreateSession()
    {
        PruneExpired();
        string sToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        dictSessions[sToken] = DateTimeOffset.UtcNow.Add(SessionLifetime);
        return sToken;
    }

    private bool VerifyPassword(string sPassword)
    {
        if (arrPasswordBytes.Length == 0)
        {
            return false;
        }

        byte[] arrProvided = Encoding.UTF8.GetBytes(sPassword);
        return arrProvided.Length == arrPasswordBytes.Length &&
               CryptographicOperations.FixedTimeEquals(arrProvided, arrPasswordBytes);
    }

    private string? TryLoadPassword(string sPath, out byte[]? arrPassword)
    {
        arrPassword = null;
        if (!File.Exists(sPath))
        {
            return null;
        }

        try
        {
            FileInfo oInfo = new(sPath);
            if (oInfo.Length > MaxPasswordFileBytes)
            {
                oLogger.Warn($"{sPath} 超过 {MaxPasswordFileBytes} 字节，将忽略并重新生成管理员密码");
                return null;
            }

            string sPassword = File.ReadAllText(sPath, Encoding.UTF8)
                .TrimEnd('\r', '\n');
            if (sPassword.Length == 0)
            {
                oLogger.Warn($"{sPath} 为空，将重新生成管理员密码");
                return null;
            }

            if (sPassword.Contains('\r') || sPassword.Contains('\n'))
            {
                oLogger.Warn($"{sPath} 包含多行内容，将忽略并重新生成管理员密码");
                return null;
            }

            if (sPassword.Length > MaxPasswordLength)
            {
                oLogger.Warn($"{sPath} 中的密码超过 {MaxPasswordLength} 个字符，将忽略并重新生成管理员密码");
                return null;
            }

            arrPassword = Encoding.UTF8.GetBytes(sPassword);
            return sPath;
        }
        catch (Exception oException)
        {
            oLogger.Error($"读取 {sPath} 失败，将尝试重新生成管理员密码", oException);
            return null;
        }
    }

    private static bool WritePasswordFile(string sPath, string sPassword)
    {
        try
        {
            File.WriteAllText(sPath, sPassword + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(
                        sPath,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch
                {
                    // 某些文件系统不支持 Unix 权限，忽略。
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string GeneratePassword(int iLength)
    {
        const string sAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        StringBuilder oBuilder = new(iLength);
        for (int i = 0; i < iLength; i++)
        {
            oBuilder.Append(sAlphabet[RandomNumberGenerator.GetInt32(sAlphabet.Length)]);
        }

        return oBuilder.ToString();
    }

    private bool IsRateLimited(string sIpAddress)
    {
        lock (oAttemptLock)
        {
            if (!dictAttempts.TryGetValue(sIpAddress, out LoginAttemptState? oState))
            {
                return false;
            }

            oState.Prune();
            return oState.Failures.Count >= MaxFailedAttemptsPerMinute;
        }
    }

    private int RecordFailure(string sIpAddress)
    {
        lock (oAttemptLock)
        {
            if (dictAttempts.Count > MaxTrackedAddresses)
            {
                foreach (string sKey in dictAttempts.Keys.Take(256))
                {
                    dictAttempts.TryRemove(sKey, out _);
                }
            }

            LoginAttemptState oState = dictAttempts.GetOrAdd(sIpAddress, _ => new LoginAttemptState());
            oState.Prune();
            DateTimeOffset tsNow = DateTimeOffset.UtcNow;
            oState.Failures.Enqueue(tsNow);
            oState.RecentFailures.Enqueue(tsNow);
            if (oState.RecentFailures.Count >= LockoutFailureThreshold)
            {
                oState.LockedUntil = tsNow.Add(LockoutDuration);
                oLogger.Warn($"IP {sIpAddress} 连续 {oState.RecentFailures.Count} 次管理员密码错误，已锁定 45 分钟");
                return (int)Math.Ceiling(LockoutDuration.TotalSeconds);
            }

            return 0;
        }
    }

    private void ResetFailures(string sIpAddress)
    {
        lock (oAttemptLock)
        {
            dictAttempts.TryRemove(sIpAddress, out _);
        }
    }

    private sealed class LoginAttemptState
    {
        private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
        public Queue<DateTimeOffset> Failures { get; } = new();
        public Queue<DateTimeOffset> RecentFailures { get; } = new();
        public DateTimeOffset? LockedUntil { get; set; }

        public void Prune()
        {
            DateTimeOffset tsNow = DateTimeOffset.UtcNow;
            DateTimeOffset tsCutoff = tsNow - Window;
            while (Failures.Count > 0 && Failures.Peek() < tsCutoff)
            {
                Failures.Dequeue();
            }

            DateTimeOffset tsFailureCutoff = tsNow - FailureWindow;
            while (RecentFailures.Count > 0 && RecentFailures.Peek() < tsFailureCutoff)
            {
                RecentFailures.Dequeue();
            }

            if (LockedUntil is DateTimeOffset tsLockedUntil && tsLockedUntil <= tsNow)
            {
                LockedUntil = null;
                RecentFailures.Clear();
            }
        }
    }
}
