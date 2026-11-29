using System.Text;
using System.Text.Json;
using ServerDashboard.Web;

namespace ServerDashboard.Logging;

/// <summary>持久化到 JSON 日志文件中的一条日志。</summary>
public sealed class LogEntry
{
    public DateTimeOffset Timestamp { get; set; }
    public string Level { get; set; } = "Info";
    public string Message { get; set; } = string.Empty;
}

/// <summary>日志文件结构。</summary>
public sealed class LogFile
{
    public List<LogEntry> Entries { get; set; } = new();
}

/// <summary>
/// 轻量文件日志：控制台输出 + Data/Logs/yyyy-MM-dd.json。
/// 使用定时批量落盘，Error 级别立即落盘；单文件条目数有上限。
/// </summary>
public sealed class AppLogger : IDisposable
{
    private const int MaxEntriesPerFile = 20000;

    private readonly object oLock = new();
    private readonly string sLogDirectory;
    private readonly List<LogEntry> lstPendingEntries = new();
    private readonly Timer oFlushTimer;
    private List<LogEntry> lstFileEntries = new();
    private string sCurrentDate = string.Empty;
    private bool bFileWritable = true;
    private bool bDisposed;

    public AppLogger(string sLogDirectory)
    {
        this.sLogDirectory = sLogDirectory;
        oFlushTimer = new Timer(_ => Flush(), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
    }

    public void Info(string sMessage) => Write("Info", sMessage, null);

    public void Warn(string sMessage) => Write("Warn", sMessage, null);

    public void Error(string sMessage, Exception? oException = null) => Write("Error", sMessage, oException);

    private void Write(string sLevel, string sMessage, Exception? oException)
    {
        string sFullMessage = oException == null
            ? sMessage
            : $"{sMessage} :: {oException.GetType().Name}: {oException.Message}";

        string sConsoleLine = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] [{sLevel}] {sFullMessage}";
        try
        {
            Console.WriteLine(sConsoleLine);
        }
        catch
        {
            // 服务模式或输出被重定向时忽略控制台异常。
        }

        lock (oLock)
        {
            if (bDisposed)
            {
                return;
            }

            lstPendingEntries.Add(new LogEntry
            {
                Timestamp = DateTimeOffset.Now,
                Level = sLevel,
                Message = sFullMessage
            });

            if (lstPendingEntries.Count > 5000)
            {
                lstPendingEntries.RemoveRange(0, lstPendingEntries.Count - 5000);
            }
        }

        if (string.Equals(sLevel, "Error", StringComparison.Ordinal))
        {
            Flush();
        }
    }

    /// <summary>将内存中的日志追加到当天的 JSON 文件中。</summary>
    public void Flush()
    {
        lock (oLock)
        {
            if (lstPendingEntries.Count == 0 || !bFileWritable)
            {
                return;
            }

            try
            {
                string sToday = DateTimeOffset.Now.ToString("yyyy-MM-dd");
                if (!string.Equals(sCurrentDate, sToday, StringComparison.Ordinal))
                {
                    sCurrentDate = sToday;
                    lstFileEntries = LoadEntries(GetLogFilePath(sToday));
                }

                lstFileEntries.AddRange(lstPendingEntries);
                lstPendingEntries.Clear();

                if (lstFileEntries.Count > MaxEntriesPerFile)
                {
                    lstFileEntries.RemoveRange(0, lstFileEntries.Count - MaxEntriesPerFile);
                }

                SaveEntries(GetLogFilePath(sToday), lstFileEntries);
            }
            catch
            {
                // 写日志失败时退化为仅控制台输出，避免递归报错。
                bFileWritable = false;
                lstPendingEntries.Clear();
            }
        }
    }

    private string GetLogFilePath(string sDate)
    {
        return Path.Combine(sLogDirectory, sDate + ".json");
    }

    private static List<LogEntry> LoadEntries(string sPath)
    {
        if (!File.Exists(sPath))
        {
            return new List<LogEntry>();
        }

        try
        {
            string sJson = File.ReadAllText(sPath, Encoding.UTF8);
            LogFile? oFile = JsonSerializer.Deserialize(sJson, DashboardJsonContext.Default.LogFile);
            return oFile?.Entries ?? new List<LogEntry>();
        }
        catch
        {
            try
            {
                File.Move(sPath, sPath + ".corrupt", true);
            }
            catch
            {
                // ignored
            }

            return new List<LogEntry>();
        }
    }

    private static void SaveEntries(string sPath, List<LogEntry> lstEntries)
    {
        LogFile oFile = new() { Entries = lstEntries };
        string sJson = JsonSerializer.Serialize(oFile, DashboardJsonContext.Default.LogFile);
        string sTempPath = sPath + ".tmp";
        File.WriteAllText(sTempPath, sJson, new UTF8Encoding(false));
        File.Move(sTempPath, sPath, true);
    }

    public void Dispose()
    {
        oFlushTimer.Dispose();
        lock (oLock)
        {
            Flush();
            bDisposed = true;
        }
    }
}
