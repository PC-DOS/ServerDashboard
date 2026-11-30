using System.Runtime.InteropServices;

namespace ServerDashboard;

/// <summary>
/// 统一管理程序目录、配置文件和 Data 数据目录。
/// 数据目录优先使用可执行文件旁边的 Data 目录；若不可写则回退到系统数据目录。
/// </summary>
public static class AppPaths
{
    public static string BaseDirectory { get; private set; } = AppContext.BaseDirectory;
    public static string ConfigPath { get; private set; } = Path.Combine(AppContext.BaseDirectory, "Config.cfg");
    public static string IconsDirectory { get; private set; } = Path.Combine(AppContext.BaseDirectory, "Icons");
    public static string FavIconsDirectory { get; private set; } = Path.Combine(AppContext.BaseDirectory, "FavIcons");
    public static string DataDirectory { get; private set; } = Path.Combine(AppContext.BaseDirectory, "Data");
    public static string HistoryDirectory { get; private set; } = Path.Combine(AppContext.BaseDirectory, "Data", "History");
    public static string LogsDirectory { get; private set; } = Path.Combine(AppContext.BaseDirectory, "Data", "Logs");
    public static string DataDirectoryNote { get; private set; } = string.Empty;

    public static void Initialize()
    {
        BaseDirectory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        ConfigPath = Path.Combine(BaseDirectory, "Config.cfg");
        IconsDirectory = Path.Combine(BaseDirectory, "Icons");
        FavIconsDirectory = Path.Combine(BaseDirectory, "FavIcons");

        string sPreferredData = Path.Combine(BaseDirectory, "Data");
        string sFallbackData = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ServerDashboard", "Data")
            : "/var/lib/server-dashboard";

        DataDirectory = EnsureWritableDirectory(sPreferredData, sFallbackData);
        DataDirectoryNote = string.Equals(DataDirectory, sPreferredData, StringComparison.OrdinalIgnoreCase)
            ? "程序目录"
            : "系统数据目录";
        HistoryDirectory = Path.Combine(DataDirectory, "History");
        LogsDirectory = Path.Combine(DataDirectory, "Logs");

        TryCreateDirectory(HistoryDirectory);
        TryCreateDirectory(LogsDirectory);
    }

    private static string EnsureWritableDirectory(string sPreferred, string sFallback)
    {
        foreach (string sCandidate in new[] { sPreferred, sFallback })
        {
            if (!TryCreateDirectory(sCandidate))
            {
                continue;
            }

            try
            {
                string sProbe = Path.Combine(sCandidate, ".write-probe-" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(sProbe, "ok");
                File.Delete(sProbe);
                return sCandidate;
            }
            catch
            {
                // Try next candidate.
            }
        }

        string sTemp = Path.Combine(Path.GetTempPath(), "ServerDashboard-Data");
        TryCreateDirectory(sTemp);
        return sTemp;
    }

    private static bool TryCreateDirectory(string sPath)
    {
        try
        {
            Directory.CreateDirectory(sPath);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
