using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using ServerDashboard.Configuration;
using ServerDashboard.Logging;

namespace ServerDashboard.Security;

public enum AdminLoginStatus
{
    Success,
    InvalidPassword,
    TooManyAttempts
}

/// <summary>
/// 简单的管理员模式：MD5 密码校验 + 服务端随机会话 Cookie。
/// 未配置密码时，启动阶段生成本次运行使用的 8 位随机密码并写入 DefaultPass.txt。
/// </summary>
public sealed class AdminAuthService
{
    public const string CookieName = "ServerDashboardAdmin";
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(8);

    private const int MaxFailedAttemptsPerMinute = 5;
    private const int MaxTrackedAddresses = 4096;

    private readonly ConfigService oConfigService;
    private readonly AppLogger oLogger;
    private readonly ConcurrentDictionary<string, DateTimeOffset> dictSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LoginAttemptState> dictAttempts = new(StringComparer.Ordinal);
    private readonly object oAttemptLock = new();
    private readonly object oGenerateLock = new();

    private string? sGeneratedMd5;

    public AdminAuthService(ConfigService oConfigService, AppLogger oLogger)
    {
        this.oConfigService = oConfigService;
        this.oLogger = oLogger;

        if (string.IsNullOrWhiteSpace(oConfigService.Current.Config.AdminPasswordMD5))
        {
            EnsureGeneratedPassword();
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

    public AdminLoginStatus TryLogin(string? sPassword, string sIpAddress, out string? sToken)
    {
        sToken = null;
        if (IsRateLimited(sIpAddress))
        {
            return AdminLoginStatus.TooManyAttempts;
        }

        if (string.IsNullOrEmpty(sPassword) || !VerifyPassword(sPassword))
        {
            RecordFailure(sIpAddress);
            return AdminLoginStatus.InvalidPassword;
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
        string sExpected = GetEffectiveMd5();
        if (string.IsNullOrWhiteSpace(sExpected))
        {
            return false;
        }

        byte[] arrComputed = Encoding.ASCII.GetBytes(ComputeMd5(sPassword));
        byte[] arrExpected = Encoding.ASCII.GetBytes(sExpected);
        return arrComputed.Length == arrExpected.Length &&
               CryptographicOperations.FixedTimeEquals(arrComputed, arrExpected);
    }

    private string GetEffectiveMd5()
    {
        string sConfigured = (oConfigService.Current.Config.AdminPasswordMD5 ?? string.Empty).Trim().ToLowerInvariant();
        if (sConfigured.Length == 32 && sConfigured.All(Uri.IsHexDigit))
        {
            return sConfigured;
        }

        EnsureGeneratedPassword();
        return sGeneratedMd5 ?? string.Empty;
    }

    private void EnsureGeneratedPassword()
    {
        if (!string.IsNullOrWhiteSpace(sGeneratedMd5))
        {
            return;
        }

        lock (oGenerateLock)
        {
            if (!string.IsNullOrWhiteSpace(sGeneratedMd5))
            {
                return;
            }

            string sPassword = GeneratePassword(8);
            string sPrimaryPath = Path.Combine(AppPaths.BaseDirectory, "DefaultPass.txt");
            string sFallbackPath = Path.Combine(AppPaths.DataDirectory, "DefaultPass.txt");
            string? sWrittenPath = WritePasswordFile(sPrimaryPath, sPassword) ? sPrimaryPath : null;
            sWrittenPath ??= WritePasswordFile(sFallbackPath, sPassword) ? sFallbackPath : null;

            if (sWrittenPath != null)
            {
                oLogger.Warn($"AdminPasswordMD5 为空，已生成本次运行的随机管理员密码，写入：{sWrittenPath}");
            }
            else
            {
                oLogger.Error("AdminPasswordMD5 为空，且无法写入 DefaultPass.txt；管理员模式将不可用，请在 Config.cfg 中设置 MD5");
            }

            sGeneratedMd5 = ComputeMd5(sPassword);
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

    private static string ComputeMd5(string sValue)
    {
        byte[] arrHash = MD5.HashData(Encoding.UTF8.GetBytes(sValue));
        return Convert.ToHexString(arrHash).ToLowerInvariant();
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

    private void RecordFailure(string sIpAddress)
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
            oState.Failures.Enqueue(DateTimeOffset.UtcNow);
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

        public void Prune()
        {
            DateTimeOffset tsCutoff = DateTimeOffset.UtcNow - Window;
            while (Failures.Count > 0 && Failures.Peek() < tsCutoff)
            {
                Failures.Dequeue();
            }
        }
    }
}
