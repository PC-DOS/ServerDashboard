using System.Diagnostics;

namespace ServerDashboard.Security;

/// <summary>
/// 基于滑动窗口的单 IP 命令提交限流器。
/// TrafficControl 表示每个 IP 在任意 1 秒窗口内允许提交的命令数。
/// </summary>
public sealed class RateLimiter
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan EntryLifetime = TimeSpan.FromSeconds(30);

    private readonly object oLock = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> dictRequests = new(StringComparer.Ordinal);
    private DateTimeOffset tsLastCleanup = DateTimeOffset.UtcNow;
    private int iCallCounter;

    public bool TryAcquire(string sIpAddress, int iLimitPerSecond, string? sScope = null)
    {
        if (iLimitPerSecond <= 0)
        {
            return true;
        }

        DateTimeOffset tsNow = DateTimeOffset.UtcNow;
        string sKey = string.IsNullOrWhiteSpace(sIpAddress) ? "unknown" : sIpAddress;
        if (!string.IsNullOrWhiteSpace(sScope))
        {
            sKey += "|" + sScope;
        }

        lock (oLock)
        {
            if (!dictRequests.TryGetValue(sKey, out Queue<DateTimeOffset>? oQueue))
            {
                oQueue = new Queue<DateTimeOffset>();
                dictRequests[sKey] = oQueue;
            }

            while (oQueue.Count > 0 && tsNow - oQueue.Peek() >= Window)
            {
                oQueue.Dequeue();
            }

            if (oQueue.Count >= iLimitPerSecond)
            {
                return false;
            }

            oQueue.Enqueue(tsNow);

            iCallCounter++;
            if (iCallCounter % 200 == 0 || tsNow - tsLastCleanup > EntryLifetime)
            {
                Cleanup(tsNow);
            }

            return true;
        }
    }

    private void Cleanup(DateTimeOffset tsNow)
    {
        List<string> lstExpired = new();
        foreach ((string sKey, Queue<DateTimeOffset> oQueue) in dictRequests)
        {
            while (oQueue.Count > 0 && tsNow - oQueue.Peek() >= Window)
            {
                oQueue.Dequeue();
            }

            if (oQueue.Count == 0)
            {
                lstExpired.Add(sKey);
            }
        }

        foreach (string sKey in lstExpired)
        {
            dictRequests.Remove(sKey);
        }

        tsLastCleanup = tsNow;
    }

    /// <summary>供测试/诊断使用，返回当前窗口内的请求数。</summary>
    public int GetCurrentCount(string sIpAddress)
    {
        lock (oLock)
        {
            if (!dictRequests.TryGetValue(sIpAddress, out Queue<DateTimeOffset>? oQueue))
            {
                return 0;
            }

            DateTimeOffset tsNow = DateTimeOffset.UtcNow;
            while (oQueue.Count > 0 && tsNow - oQueue.Peek() >= Window)
            {
                oQueue.Dequeue();
            }

            return oQueue.Count;
        }
    }
}
