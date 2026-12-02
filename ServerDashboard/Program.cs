using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting.WindowsServices;
using ServerDashboard;
using ServerDashboard.Configuration;
using ServerDashboard.Devices;
using ServerDashboard.Disks;
using ServerDashboard.Files;
using ServerDashboard.Logging;
using ServerDashboard.Metrics;
using ServerDashboard.Monitoring;
using ServerDashboard.Network;
using ServerDashboard.Processes;
using ServerDashboard.Security;
using ServerDashboard.Services;
using ServerDashboard.State;
using ServerDashboard.Terminal;
using ServerDashboard.Users;
using ServerDashboard.Web;

AppPaths.Initialize();

using AppLogger oLogger = new(AppPaths.LogsDirectory);
oLogger.Info("============================================================");
oLogger.Info($"Server Dashboard v{GetVersion()} 正在启动");
oLogger.Info($"程序目录：{AppPaths.BaseDirectory}");
oLogger.Info($"数据目录：{AppPaths.DataDirectory}（{AppPaths.DataDirectoryNote}）");
oLogger.Info($"操作系统：{Environment.OSVersion} / {System.Runtime.InteropServices.RuntimeInformation.OSDescription} / {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");

using ConfigService oConfigService = new(AppPaths.ConfigPath, oLogger);
AdminAuthService oAdminAuthService = new(oLogger);
DashboardConfig oStartupConfig = oConfigService.Current.Config;
int iPort = oStartupConfig.Port;

bool bIsElevated = PrivilegeCheck.IsElevated();
if (bIsElevated)
{
    oLogger.Info("权限检查通过：当前进程具有管理员/root 权限");
}
else
{
    oLogger.Warn("权限检查：当前进程未以管理员/root 权限运行。监控与网页浏览可用，但 Linux 磁盘挂载等功能将不可用。");
}

if (oStartupConfig.TrafficControl > 0)
{
    oLogger.Info($"流量控制：已启用，每个 IP 每秒最多提交 {oStartupConfig.TrafficControl} 条命令");
}
else
{
    oLogger.Info("流量控制：未启用");
}

WebApplicationOptions oWebOptions = new()
{
    Args = args,
    ContentRootPath = AppPaths.BaseDirectory,
    ApplicationName = typeof(Program).Assembly.GetName().Name
};

WebApplicationBuilder oBuilder = WebApplication.CreateBuilder(oWebOptions);

if (OperatingSystem.IsWindows())
{
    oBuilder.Host.UseWindowsService(oOptions => oOptions.ServiceName = "ServerDashboard");
}

oBuilder.Logging.ClearProviders();
oBuilder.Logging.AddSimpleConsole(oOptions =>
{
    oOptions.SingleLine = true;
    oOptions.TimestampFormat = "HH:mm:ss ";
});
oBuilder.Logging.SetMinimumLevel(LogLevel.Warning);

oBuilder.Services.Configure<HostOptions>(oOptions =>
{
    oOptions.ShutdownTimeout = TimeSpan.FromSeconds(10);
});

oBuilder.Services.Configure<FormOptions>(oOptions =>
{
    oOptions.MultipartBodyLengthLimit = long.MaxValue;
});

oBuilder.WebHost.ConfigureKestrel(oKestrel =>
{
    oKestrel.AddServerHeader = false;
    oKestrel.ListenAnyIP(iPort);
    oKestrel.Limits.MaxRequestBodySize = 64 * 1024;
    oKestrel.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(20);
    oKestrel.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);
});

oBuilder.Services.AddSingleton(oLogger);
oBuilder.Services.AddSingleton(oConfigService);
oBuilder.Services.AddSingleton(oAdminAuthService);
oBuilder.Services.AddSingleton<MetricsProvider>();
oBuilder.Services.AddSingleton<GpuCollector>();
oBuilder.Services.AddSingleton<DashboardState>();
oBuilder.Services.AddSingleton<HistoryStore>(oProvider =>
    new HistoryStore(AppPaths.HistoryDirectory, oProvider.GetRequiredService<AppLogger>()));
oBuilder.Services.AddSingleton<CommandRunner>();
oBuilder.Services.AddSingleton<RateLimiter>();
oBuilder.Services.AddSingleton<DiskService>();
oBuilder.Services.AddSingleton<MountService>();
oBuilder.Services.AddSingleton<DiskDetailService>();
oBuilder.Services.AddSingleton<DiskUsageService>();
oBuilder.Services.AddSingleton<ProcessService>();
oBuilder.Services.AddSingleton<NetworkConnectionService>();
oBuilder.Services.AddSingleton<FileMonitorService>();
oBuilder.Services.AddSingleton<DeviceInventoryService>();
oBuilder.Services.AddSingleton<LocalUserService>();
oBuilder.Services.AddSingleton<FileManagerService>();
oBuilder.Services.AddSingleton<FileTaskQueueService>();
oBuilder.Services.AddSingleton<WebTerminalService>();
oBuilder.Services.AddSingleton<IconProvider>(_ => new IconProvider(AppPaths.IconsDirectory, AppPaths.FavIconsDirectory));
oBuilder.Services.AddSingleton<WebAssets>();
oBuilder.Services.AddSingleton<MetricsSampler>();
oBuilder.Services.AddHostedService(oProvider => oProvider.GetRequiredService<MetricsSampler>());
oBuilder.Services.AddHostedService<RetentionService>();
oBuilder.Services.AddHostedService<DiskUsageWarmupService>();

WebApplication oApp = oBuilder.Build();

oApp.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(20)
});

oApp.Use(async (oContext, oNext) =>
{
    oContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
    oContext.Response.Headers["X-Frame-Options"] = "DENY";
    oContext.Response.Headers["Referrer-Policy"] = "no-referrer";
    oContext.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    oContext.Response.Headers["Content-Security-Policy"] =
        "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; " +
        "script-src 'self'; connect-src 'self'; font-src 'self'; object-src 'none'; " +
        "base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    try
    {
        await oNext(oContext);
    }
    catch (Exception oException)
    {
        oLogger.Error("处理 HTTP 请求时发生未捕获异常", oException);
        if (!oContext.Response.HasStarted)
        {
            oContext.Response.Clear();
            oContext.Response.StatusCode = StatusCodes.Status500InternalServerError;
            oContext.Response.ContentType = "application/json; charset=utf-8";
            ErrorDto oError = new() { Error = "服务器内部错误", Detail = oException.Message };
            await JsonSerializer.SerializeAsync(
                oContext.Response.Body,
                oError,
                DashboardJsonContext.Default.ErrorDto);
        }
    }
});

ApiEndpoints.Map(oApp);

oApp.Lifetime.ApplicationStarted.Register(() =>
{
    oLogger.Info("Web 服务已开始监听");
    foreach (string sUrl in GetAccessUrls(iPort))
    {
        oLogger.Info($"访问地址：{sUrl}");
    }
});

oApp.Lifetime.ApplicationStopping.Register(() =>
{
    oLogger.Info("收到停止信号，正在关闭 Web 服务…");
    oLogger.Flush();
});

int iExitCode = 0;
try
{
    await oApp.RunAsync();
}
catch (Exception oException)
{
    iExitCode = 1;
    oLogger.Error("Web 服务启动或运行失败", oException);
    if (oException is IOException || oException.InnerException is SocketException)
    {
        oLogger.Error($"请检查端口 {iPort} 是否已被占用，或改用其他端口后重启程序。");
    }
}
finally
{
    oLogger.Info($"Server Dashboard 已退出（代码 {iExitCode}）");
    oLogger.Flush();
}

return iExitCode;

static string GetVersion()
{
    return typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
}

static IEnumerable<string> GetAccessUrls(int iPort)
{
    yield return $"http://localhost:{iPort}/";

    List<string> lstAddresses = new();
    try
    {
        foreach (IPAddress oAddress in Dns.GetHostAddresses(Dns.GetHostName()))
        {
            if (oAddress.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(oAddress))
            {
                lstAddresses.Add(oAddress.ToString());
            }
        }
    }
    catch
    {
        // ignored
    }

    foreach (string sAddress in lstAddresses.Distinct().Take(5))
    {
        yield return $"http://{sAddress}:{iPort}/";
    }
}
