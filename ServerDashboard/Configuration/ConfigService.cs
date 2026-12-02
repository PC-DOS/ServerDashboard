using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ServerDashboard.Logging;
using ServerDashboard.Web;

namespace ServerDashboard.Configuration;

/// <summary>当前生效的配置快照。</summary>
public sealed class ConfigSnapshot
{
    public ConfigSnapshot(DashboardConfig oConfig, DateTimeOffset tsLoadedAt, int iVersion)
    {
        Config = oConfig;
        LoadedAt = tsLoadedAt;
        Version = iVersion;
    }

    public DashboardConfig Config { get; }
    public DateTimeOffset LoadedAt { get; }
    public int Version { get; }
}

/// <summary>
/// 加载 Config.cfg，支持周期性重载。端口只在启动时生效。
/// </summary>
public sealed class ConfigService : IDisposable
{
    private readonly object oLock = new();
    private readonly AppLogger oLogger;
    private readonly string sConfigPath;
    private readonly Timer oReloadTimer;
    private ConfigSnapshot oCurrent = null!;
    private string sConfigFingerprint = string.Empty;
    private int? iLastWarnedPort;

    public ConfigService(string sConfigPath, AppLogger oLogger)
    {
        this.sConfigPath = sConfigPath;
        this.oLogger = oLogger;

        DashboardConfig oConfig = LoadOrCreateConfig();
        oCurrent = new ConfigSnapshot(oConfig, DateTimeOffset.Now, 1);
        sConfigFingerprint = ComputeFingerprint(oConfig);

        int iReloadSeconds = GetReloadIntervalSeconds();
        oReloadTimer = new Timer(_ => Reload(), null, TimeSpan.FromSeconds(iReloadSeconds), TimeSpan.FromSeconds(iReloadSeconds));
        oLogger.Info($"配置已加载：{sConfigPath}（重载间隔 {iReloadSeconds} 秒，工具 {oConfig.MaintenanceTools.Count} 个）");
    }

    public ConfigSnapshot Current => Volatile.Read(ref oCurrent);

    public int ReloadIntervalSeconds => GetReloadIntervalSeconds();

    private static int GetReloadIntervalSeconds()
    {
        string? sOverride = Environment.GetEnvironmentVariable("SERVERDASHBOARD_CONFIG_RELOAD_SECONDS");
        if (int.TryParse(sOverride, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iSeconds) && iSeconds >= 2 && iSeconds <= 3600)
        {
            return iSeconds;
        }

        return 300;
    }

    private DashboardConfig LoadOrCreateConfig()
    {
        try
        {
            if (!File.Exists(sConfigPath))
            {
                string sDefaultJson = ReadEmbeddedDefaultConfig();
                try
                {
                    File.WriteAllText(sConfigPath, sDefaultJson, new UTF8Encoding(false));
                    oLogger.Info($"未找到 Config.cfg，已写入默认配置：{sConfigPath}");
                }
                catch (Exception oException)
                {
                    oLogger.Warn($"未找到 Config.cfg 且无法写入默认配置，将使用内置默认值：{oException.Message}");
                }

                return Normalize(DeserializeConfig(sDefaultJson));
            }

            string sJson = File.ReadAllText(sConfigPath, Encoding.UTF8);
            return Normalize(DeserializeConfig(sJson));
        }
        catch (Exception oException)
        {
            oLogger.Error("加载 Config.cfg 失败，已使用内置默认配置", oException);
            try
            {
                return Normalize(DeserializeConfig(ReadEmbeddedDefaultConfig()));
            }
            catch (Exception oFallbackException)
            {
                oLogger.Error("解析内置默认配置失败", oFallbackException);
                return Normalize(new DashboardConfig());
            }
        }
    }

    private static DashboardConfig DeserializeConfig(string sJson)
    {
        DashboardConfig? oConfig = JsonSerializer.Deserialize(sJson, DashboardJsonContext.Default.DashboardConfig);
        return oConfig ?? new DashboardConfig();
    }

    private static string ReadEmbeddedDefaultConfig()
    {
        Assembly oAssembly = typeof(ConfigService).Assembly;
        using Stream? oStream = oAssembly.GetManifestResourceStream("ServerDashboard.Resources.DefaultCfg.json");
        if (oStream == null)
        {
            return JsonSerializer.Serialize(new DashboardConfig(), DashboardJsonContext.Default.DashboardConfig);
        }

        using StreamReader oReader = new(oStream, Encoding.UTF8);
        return oReader.ReadToEnd();
    }

    /// <summary>重新读取配置文件；端口变更会被忽略（保持当前监听端口）。</summary>
    public void Reload()
    {
        lock (oLock)
        {
            try
            {
                if (!File.Exists(sConfigPath))
                {
                    oLogger.Warn("配置重载失败：Config.cfg 不存在，继续使用当前配置");
                    return;
                }

                string sJson = File.ReadAllText(sConfigPath, Encoding.UTF8);
                DashboardConfig oNewConfig = Normalize(DeserializeConfig(sJson));
                ConfigSnapshot oOldSnapshot = oCurrent;

                if (oNewConfig.Port != oOldSnapshot.Config.Port)
                {
                    if (iLastWarnedPort != oNewConfig.Port)
                    {
                        oLogger.Warn($"检测到 Port 由 {oOldSnapshot.Config.Port} 变更为 {oNewConfig.Port}；端口修改需重启程序后生效，本次重载忽略该变更");
                        iLastWarnedPort = oNewConfig.Port;
                    }

                    oNewConfig.Port = oOldSnapshot.Config.Port;
                }

                string sNewFingerprint = ComputeFingerprint(oNewConfig);
                if (string.Equals(sNewFingerprint, sConfigFingerprint, StringComparison.Ordinal))
                {
                    // 配置内容没有变化，不递增版本，避免前端无意义刷新。
                    return;
                }

                sConfigFingerprint = sNewFingerprint;
                int iNewVersion = oOldSnapshot.Version + 1;
                ConfigSnapshot oNewSnapshot = new(oNewConfig, DateTimeOffset.Now, iNewVersion);
                Volatile.Write(ref oCurrent, oNewSnapshot);
                oLogger.Info($"配置已重载：标题“{oNewConfig.Title}”，工具 {oNewConfig.MaintenanceTools.Count} 个，通知{(string.IsNullOrWhiteSpace(oNewConfig.Notification) ? "已清空" : "已更新")}，版本 {iNewVersion}");
            }
            catch (Exception oException)
            {
                oLogger.Error("配置重载失败，继续使用上一版本配置", oException);
            }
        }
    }

    private static string ComputeFingerprint(DashboardConfig oConfig)
    {
        return JsonSerializer.Serialize(oConfig, DashboardJsonContext.Default.DashboardConfig);
    }

    private DashboardConfig Normalize(DashboardConfig oConfig)
    {        if (oConfig.Port < 1 || oConfig.Port > 65535)
        {
            oLogger.Warn($"配置中的 Port={oConfig.Port} 无效，使用默认端口 5245");
            oConfig.Port = 5245;
        }

        oConfig.Title = string.IsNullOrWhiteSpace(oConfig.Title) ? "运维看板" : oConfig.Title.Trim();
        if (oConfig.Title.Length > 120)
        {
            oConfig.Title = oConfig.Title[..120];
        }

        oConfig.Icon = string.IsNullOrWhiteSpace(oConfig.Icon) ? "Icons/controlpanel.png" : oConfig.Icon.Trim();
        if (oConfig.Icon.Length > 512)
        {
            oConfig.Icon = "Icons/controlpanel.png";
        }

        oConfig.FavIcon = string.IsNullOrWhiteSpace(oConfig.FavIcon) ? oConfig.Icon : oConfig.FavIcon.Trim();
        if (oConfig.FavIcon.Length > 512)
        {
            oConfig.FavIcon = oConfig.Icon;
        }

        oConfig.Notification = string.IsNullOrWhiteSpace(oConfig.Notification) ? null : oConfig.Notification.Trim();
        if (oConfig.Notification is { Length: > 4000 })
        {
            oConfig.Notification = oConfig.Notification[..4000];
        }

        if (oConfig.TrafficControl < 0)
        {
            oConfig.TrafficControl = 0;
        }
        else if (oConfig.TrafficControl > 10000)
        {
            oConfig.TrafficControl = 10000;
        }

        if (double.IsNaN(oConfig.FileUploadSizeLimitGB) || double.IsInfinity(oConfig.FileUploadSizeLimitGB))
        {
            oConfig.FileUploadSizeLimitGB = 0;
        }

        oConfig.MaintenanceTools ??= new List<MaintenanceToolConfig>();
        if (oConfig.MaintenanceTools.Count > 200)
        {
            oConfig.MaintenanceTools = oConfig.MaintenanceTools.Take(200).ToList();
        }

        List<MaintenanceToolConfig> lstNormalizedTools = new();
        foreach (MaintenanceToolConfig? oTool in oConfig.MaintenanceTools)
        {
            if (oTool == null)
            {
                continue;
            }

            oTool.Name = string.IsNullOrWhiteSpace(oTool.Name) ? "未命名工具" : oTool.Name.Trim();
            if (oTool.Name.Length > 120)
            {
                oTool.Name = oTool.Name[..120];
            }

            oTool.Icon = string.IsNullOrWhiteSpace(oTool.Icon) ? "Icons/controlpanel.png" : oTool.Icon.Trim();
            if (oTool.Icon.Length > 512)
            {
                oTool.Icon = "Icons/controlpanel.png";
            }

            oTool.ResultPromptType = NormalizePromptType(oTool.ResultPromptType);

            if (oTool.TrafficControlOverride < 0)
            {
                oTool.TrafficControlOverride = 0;
            }
            else if (oTool.TrafficControlOverride > 10000)
            {
                oTool.TrafficControlOverride = 10000;
            }

            oTool.Commands ??= new List<string>();
            oTool.Commands = oTool.Commands
                .Where(sCommand => !string.IsNullOrWhiteSpace(sCommand))
                .Select(sCommand => sCommand.Trim())
                .Take(50)
                .ToList();

            oTool.Widgets ??= new List<WidgetConfig>();
            List<WidgetConfig> lstWidgets = new();
            foreach (WidgetConfig? oWidget in oTool.Widgets.Take(50))
            {
                if (oWidget == null)
                {
                    continue;
                }

                string? sNormalizedType = NormalizeWidgetType(oWidget.Type);
                if (sNormalizedType == null)
                {
                    oLogger.Warn($"工具“{oTool.Name}”包含未知控件类型，已忽略该控件");
                    continue;
                }

                oWidget.Type = sNormalizedType;

                oWidget.Text ??= string.Empty;
                if (oWidget.Text.Length > 2000)
                {
                    oWidget.Text = oWidget.Text[..2000];
                }

                if (oWidget.Type == "TextBox")
                {
                    oWidget.ResultVar = oWidget.ResultVar?.Trim();
                    if (string.IsNullOrWhiteSpace(oWidget.ResultVar))
                    {
                        oLogger.Warn($"工具“{oTool.Name}”的输入框缺少 ResultVar，已忽略该控件");
                        continue;
                    }

                    if (oWidget.ResultVar.Length > 64)
                    {
                        oWidget.ResultVar = oWidget.ResultVar[..64];
                    }
                }
                else
                {
                    oWidget.ResultVar = null;
                }

                lstWidgets.Add(oWidget);
            }

            oTool.Widgets = lstWidgets;
            if (oTool.Commands.Count == 0)
            {
                oLogger.Warn($"工具“{oTool.Name}”没有可执行指令");
            }

            lstNormalizedTools.Add(oTool);
        }

        oConfig.MaintenanceTools = lstNormalizedTools;
        return oConfig;
    }

    private static string? NormalizeWidgetType(string? sType)
    {
        if (string.Equals(sType, "TextBlock", StringComparison.OrdinalIgnoreCase))
        {
            return "TextBlock";
        }

        if (string.Equals(sType, "TextBox", StringComparison.OrdinalIgnoreCase))
        {
            return "TextBox";
        }

        return null;
    }

    private static string NormalizePromptType(string? sType)
    {
        if (string.Equals(sType, "RawResult", StringComparison.OrdinalIgnoreCase))
        {
            return "RawResult";
        }

        if (string.Equals(sType, "None", StringComparison.OrdinalIgnoreCase))
        {
            return "None";
        }

        return "IsSuccess";
    }

    public void Dispose()
    {
        oReloadTimer.Dispose();
    }
}
