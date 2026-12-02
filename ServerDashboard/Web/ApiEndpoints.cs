using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Features;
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

namespace ServerDashboard.Web;

/// <summary>注册所有 HTTP 路由。</summary>
public static class ApiEndpoints
{
    private const int MaxJsonBodyBytes = 32 * 1024;
    private const int MaxStepOutputCharacters = 20 * 1024;
    private const long UploadRequestOverheadBytes = 8L * 1024 * 1024;

    public static void Map(WebApplication oApp)
    {
        AppLogger oLogger = oApp.Services.GetRequiredService<AppLogger>();
        ConfigService oConfigService = oApp.Services.GetRequiredService<ConfigService>();
        DashboardState oState = oApp.Services.GetRequiredService<DashboardState>();
        MetricsProvider oMetrics = oApp.Services.GetRequiredService<MetricsProvider>();
        IconProvider oIcons = oApp.Services.GetRequiredService<IconProvider>();
        WebAssets oWebAssets = oApp.Services.GetRequiredService<WebAssets>();
        DiskService oDiskService = oApp.Services.GetRequiredService<DiskService>();
        MountService oMountService = oApp.Services.GetRequiredService<MountService>();
        DiskDetailService oDiskDetailService = oApp.Services.GetRequiredService<DiskDetailService>();
        HistoryStore oHistoryStore = oApp.Services.GetRequiredService<HistoryStore>();
        CommandRunner oCommandRunner = oApp.Services.GetRequiredService<CommandRunner>();
        RateLimiter oRateLimiter = oApp.Services.GetRequiredService<RateLimiter>();
        AdminAuthService oAdminAuthService = oApp.Services.GetRequiredService<AdminAuthService>();
        DiskUsageService oDiskUsageService = oApp.Services.GetRequiredService<DiskUsageService>();
        ProcessService oProcessService = oApp.Services.GetRequiredService<ProcessService>();
        NetworkConnectionService oNetworkService = oApp.Services.GetRequiredService<NetworkConnectionService>();
        FileMonitorService oFileMonitorService = oApp.Services.GetRequiredService<FileMonitorService>();
        DeviceInventoryService oDeviceService = oApp.Services.GetRequiredService<DeviceInventoryService>();
        LocalUserService oLocalUserService = oApp.Services.GetRequiredService<LocalUserService>();
        FileManagerService oFileManagerService = oApp.Services.GetRequiredService<FileManagerService>();
        FileTaskQueueService oFileTaskQueue = oApp.Services.GetRequiredService<FileTaskQueueService>();
        WebTerminalService oWebTerminal = oApp.Services.GetRequiredService<WebTerminalService>();

        MapAsset(oApp, oWebAssets, "/");
        MapAsset(oApp, oWebAssets, "/index.html");
        MapAsset(oApp, oWebAssets, "/app.css");
        MapAsset(oApp, oWebAssets, "/app.js");

        oApp.Map("/ws/terminal", async oContext =>
        {
            if (!oAdminAuthService.IsAdmin(oContext))
            {
                oContext.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await oWebTerminal.HandleAsync(oContext);
        });

        oApp.MapGet("/favicon.ico", async oContext =>
        {
            if (!oIcons.TryGetIcon(oConfigService.Current.Config.FavIcon, out byte[] arrBytes, out string sContentType, out _))
            {
                oContext.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            oContext.Response.ContentType = sContentType;
            oContext.Response.Headers.CacheControl = "no-cache";
            await oContext.Response.Body.WriteAsync(arrBytes, oContext.RequestAborted);
        });

        oApp.MapGet("/api/icon", async oContext =>
        {
            string? sPath = oContext.Request.Query["path"];
            if (!oIcons.TryGetIcon(sPath, out byte[] arrBytes, out string sContentType, out _))
            {
                oContext.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            oContext.Response.ContentType = sContentType;
            oContext.Response.Headers.CacheControl = "no-cache";
            await oContext.Response.Body.WriteAsync(arrBytes, oContext.RequestAborted);
        });

        oApp.MapGet("/api/health", async oContext =>
        {
            HealthDto oDto = new()
            {
                Status = "ok",
                Version = GetVersion(),
                ServerTime = DateTimeOffset.Now,
                UptimeSeconds = Math.Max(0, oMetrics.GetUptimeSeconds())
            };

            await WriteJsonAsync(oContext, oDto, DashboardJsonContext.Default.HealthDto);
        });

        oApp.MapGet("/api/overview", async oContext =>
        {
            try
            {
                ConfigSnapshot oConfigSnapshot = oConfigService.Current;
                OverviewDto oDto = DtoFactory.BuildOverview(
                    oState,
                    oConfigSnapshot,
                    oMetrics.GetHostInfo(),
                    oMetrics,
                    oIcons,
                    oConfigSnapshot.Config.Port,
                    oConfigService.ReloadIntervalSeconds,
                    oAdminAuthService.IsAdmin(oContext));

                await WriteJsonAsync(oContext, oDto, DashboardJsonContext.Default.OverviewDto);
            }
            catch (Exception oException)
            {
                oLogger.Error("生成概览数据失败", oException);
                await WriteErrorAsync(oContext, StatusCodes.Status500InternalServerError, "生成概览数据失败", oException.Message);
            }
        });

        oApp.MapPost("/api/admin/login", async oContext =>
        {
            oContext.Response.Headers["Cache-Control"] = "no-store";
            if (oContext.Request.ContentLength is > MaxJsonBodyBytes)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status413PayloadTooLarge, "请求内容过大");
                return;
            }

            AdminLoginRequest? oRequest;
            try
            {
                oRequest = await JsonSerializer.DeserializeAsync(
                    oContext.Request.Body,
                    DashboardJsonContext.Default.AdminLoginRequest,
                    oContext.RequestAborted);
            }
            catch (JsonException oException)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "请求 JSON 无效", oException.Message);
                return;
            }

            string sPassword = oRequest?.Password ?? string.Empty;
            if (sPassword.Length == 0 || sPassword.Length > 256)
            {
                await WriteJsonAsync(
                    oContext,
                    new AdminLoginResponse { Success = false, Message = "管理员密码错误", AdminMode = false },
                    DashboardJsonContext.Default.AdminLoginResponse,
                    StatusCodes.Status401Unauthorized);
                return;
            }

            string sIp = GetClientIp(oContext);
            AdminLoginStatus eStatus = oAdminAuthService.TryLogin(sPassword, sIp, out string? sToken, out int iRetryAfterSeconds);
            if (eStatus == AdminLoginStatus.LockedOut)
            {
                oContext.Response.Headers["Retry-After"] = iRetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                int iMinutes = Math.Max(1, (int)Math.Ceiling(iRetryAfterSeconds / 60.0));
                await WriteJsonAsync(
                    oContext,
                    new AdminLoginResponse { Success = false, Message = $"密码失败次数过多，请在 {iMinutes} 分钟后再试", AdminMode = false },
                    DashboardJsonContext.Default.AdminLoginResponse,
                    StatusCodes.Status429TooManyRequests);
                return;
            }

            if (eStatus == AdminLoginStatus.TooManyAttempts)
            {
                oContext.Response.Headers["Retry-After"] = "60";
                await WriteJsonAsync(
                    oContext,
                    new AdminLoginResponse { Success = false, Message = "尝试次数过多，请 1 分钟后再试", AdminMode = false },
                    DashboardJsonContext.Default.AdminLoginResponse,
                    StatusCodes.Status429TooManyRequests);
                return;
            }

            if (eStatus != AdminLoginStatus.Success || string.IsNullOrWhiteSpace(sToken))
            {
                oLogger.Warn($"IP {sIp} 管理员模式登录失败");
                await WriteJsonAsync(
                    oContext,
                    new AdminLoginResponse { Success = false, Message = "管理员密码错误", AdminMode = false },
                    DashboardJsonContext.Default.AdminLoginResponse,
                    StatusCodes.Status401Unauthorized);
                return;
            }

            oContext.Response.Cookies.Append(
                AdminAuthService.CookieName,
                sToken,
                new CookieOptions
                {
                    HttpOnly = true,
                    Secure = oContext.Request.IsHttps,
                    SameSite = SameSiteMode.Strict,
                    Path = "/",
                    MaxAge = AdminAuthService.SessionLifetime
                });

            oLogger.Info($"IP {sIp} 已进入管理员模式");
            await WriteJsonAsync(
                oContext,
                new AdminLoginResponse { Success = true, Message = "已进入管理员模式", AdminMode = true },
                DashboardJsonContext.Default.AdminLoginResponse);
        });

        oApp.MapPost("/api/admin/logout", async oContext =>
        {
            oContext.Response.Headers["Cache-Control"] = "no-store";
            string sToken = oAdminAuthService.GetCookieToken(oContext);
            oAdminAuthService.RevokeSession(sToken);
            oContext.Response.Cookies.Delete(
                AdminAuthService.CookieName,
                new CookieOptions
                {
                    Secure = oContext.Request.IsHttps,
                    SameSite = SameSiteMode.Strict,
                    Path = "/"
                });

            await WriteJsonAsync(
                oContext,
                new AdminLoginResponse { Success = true, Message = "已退出管理员模式", AdminMode = false },
                DashboardJsonContext.Default.AdminLoginResponse);
        });

        oApp.MapGet("/api/history", async oContext =>
        {
            string sRange = (oContext.Request.Query["range"].ToString() ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(sRange))
            {
                sRange = "10m";
            }

            if (!TryGetHistoryWindow(sRange, out TimeSpan tsWindow))
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "不支持的历史范围");
                return;
            }

            try
            {
                DateTimeOffset tsTo = DateTimeOffset.Now;
                DateTimeOffset tsFrom = tsTo - tsWindow;
                List<MetricSample> lstSamples;
                int iResolutionSeconds;

                if (sRange == "10m")
                {
                    lstSamples = oState.GetSamples()
                        .Where(o => o.Timestamp >= tsFrom)
                        .ToList();
                    iResolutionSeconds = (int)Math.Max(1, MetricsSampler.SampleIntervalSeconds);
                }
                else
                {
                    (lstSamples, iResolutionSeconds) = oHistoryStore.QueryRange(tsFrom, tsTo, 360);
                }

                List<GpuReading> lstGpus = oState.GetLatestSample()?.Gpus.ToList() ?? new List<GpuReading>();
                HistoryDto oDto = DtoFactory.BuildHistory(sRange, lstSamples, tsFrom, tsTo, iResolutionSeconds, lstGpus);
                await WriteJsonAsync(oContext, oDto, DashboardJsonContext.Default.HistoryDto);
            }
            catch (Exception oException)
            {
                oLogger.Error("生成历史数据失败", oException);
                await WriteErrorAsync(oContext, StatusCodes.Status500InternalServerError, "生成历史数据失败", oException.Message);
            }
        });

        oApp.MapGet("/api/tools", async oContext =>
        {
            ToolsDto oDto = DtoFactory.BuildTools(oConfigService.Current, oIcons, oAdminAuthService.IsAdmin(oContext));
            await WriteJsonAsync(oContext, oDto, DashboardJsonContext.Default.ToolsDto);
        });

        oApp.MapPost("/api/tools/{index:int}/execute", async oContext =>
        {
            string sIp = GetClientIp(oContext);
            if (oContext.Request.ContentLength is > MaxJsonBodyBytes)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status413PayloadTooLarge, "请求内容过大");
                return;
            }

            if (!TryGetRouteInt(oContext, "index", out int iToolIndex))
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "工具索引无效");
                return;
            }

            ConfigSnapshot oConfigSnapshot = oConfigService.Current;
            if (iToolIndex < 0 || iToolIndex >= oConfigSnapshot.Config.MaintenanceTools.Count)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status404NotFound, "未找到指定的运维工具");
                return;
            }

            MaintenanceToolConfig oTool = oConfigSnapshot.Config.MaintenanceTools[iToolIndex];
            if (oTool.IsAdminOnly && !oAdminAuthService.IsAdmin(oContext))
            {
                await WriteErrorAsync(oContext, StatusCodes.Status403Forbidden, "该工具仅管理员模式可用，请先输入管理员密码");
                return;
            }

            if (oTool.Commands.Count == 0)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "该工具没有配置可执行指令");
                return;
            }

            int iTrafficLimit = oTool.TrafficControlOverride > 0
                ? oTool.TrafficControlOverride
                : oConfigSnapshot.Config.TrafficControl;
            string? sTrafficScope = oTool.TrafficControlOverride > 0 ? $"tool:{iToolIndex}" : null;
            if (!oRateLimiter.TryAcquire(sIp, iTrafficLimit, sTrafficScope))
            {
                oLogger.Warn($"IP {sIp} 触发流量控制，已拒绝工具“{oTool.Name}”的请求");
                oContext.Response.Headers["Retry-After"] = "1";
                await WriteErrorAsync(oContext, StatusCodes.Status429TooManyRequests, "请求过于频繁，请稍后重试");
                return;
            }

            ExecuteRequest? oRequest;
            try
            {
                oRequest = await JsonSerializer.DeserializeAsync(
                    oContext.Request.Body,
                    DashboardJsonContext.Default.ExecuteRequest,
                    oContext.RequestAborted);
            }
            catch (JsonException oException)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "请求 JSON 无效", oException.Message);
                return;
            }

            Dictionary<string, string> dictSubmitted = NormalizeVariables(oRequest?.Variables);
            if (dictSubmitted.Count > 50)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "提交的变量数量过多");
                return;
            }

            Dictionary<string, string> dictVariables = new(StringComparer.Ordinal);
            foreach (WidgetConfig oWidget in oTool.Widgets)
            {
                if (!string.Equals(oWidget.Type, "TextBox", StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(oWidget.ResultVar))
                {
                    continue;
                }

                string sName = oWidget.ResultVar;
                string sValue = dictSubmitted.TryGetValue(sName, out string? sSubmitted)
                    ? sSubmitted
                    : oWidget.Text;

                if (sValue.Length > 1024)
                {
                    await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, $"输入项“{sName}”过长");
                    return;
                }

                if (!oTool.IsInjectionCheckBypassed && !InjectionGuard.TryValidate(sValue, out string sReason))
                {
                    oLogger.Warn($"IP {sIp} 对工具“{oTool.Name}”的输入未通过注入检查：{sReason}");
                    await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, $"输入项“{sName}”未通过注入检查：{sReason}");
                    return;
                }

                dictVariables[sName] = sValue;
            }

            List<string> lstCommands = new();
            foreach (string sConfiguredCommand in oTool.Commands)
            {
                string sCommand = InjectionGuard.Substitute(sConfiguredCommand, dictVariables).Trim();
                if (string.IsNullOrWhiteSpace(sCommand))
                {
                    continue;
                }

                if (sCommand.Length > 8000)
                {
                    await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "替换变量后的指令过长");
                    return;
                }

                lstCommands.Add(sCommand);
            }

            if (lstCommands.Count == 0)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "替换变量后没有可执行指令");
                return;
            }

            ExecuteResponse oResponse = new()
            {
                PromptType = oTool.ResultPromptType
            };

            DateTimeOffset tsStart = DateTimeOffset.Now;
            int iFailedIndex = -1;
            using CancellationTokenSource oTotalTimeout = new(TimeSpan.FromMinutes(3));
            foreach (string sCommand in lstCommands)
            {
                CommandResult oResult = await oCommandRunner.RunShellCommandAsync(sCommand, oTotalTimeout.Token);
                oResponse.Steps.Add(new CommandStepDto
                {
                    Command = sCommand,
                    ExitCode = oResult.ExitCode,
                    Output = Truncate(oResult.Output, MaxStepOutputCharacters),
                    TimedOut = oResult.TimedOut
                });

                if (!oResult.Success)
                {
                    iFailedIndex = oResponse.Steps.Count - 1;
                    break;
                }
            }

            TimeSpan tsElapsed = DateTimeOffset.Now - tsStart;
            oResponse.Success = iFailedIndex < 0 && oResponse.Steps.All(o => o.ExitCode == 0 && !o.TimedOut);
            oResponse.Message = oResponse.Success
                ? $"全部指令执行成功（共 {oResponse.Steps.Count} 条，耗时 {tsElapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} 秒）"
                : iFailedIndex >= 0
                    ? $"第 {iFailedIndex + 1} 条指令执行失败（退出码 {oResponse.Steps[iFailedIndex].ExitCode}）"
                    : "指令执行失败";

            if (oResponse.Success)
            {
                oLogger.Info($"运维工具“{oTool.Name}”执行成功（IP {sIp}，{oResponse.Steps.Count} 条指令，{tsElapsed.TotalSeconds:0.0} 秒）");
            }
            else
            {
                oLogger.Warn($"运维工具“{oTool.Name}”执行失败（IP {sIp}）：{oResponse.Message}");
            }

            await WriteJsonAsync(oContext, oResponse, DashboardJsonContext.Default.ExecuteResponse);
        });

        oApp.MapGet("/api/disks", async oContext =>
        {
            try
            {
                bool bForceRefresh = string.Equals(
                    oContext.Request.Query["refresh"].ToString(),
                    "1",
                    StringComparison.Ordinal);

                DiskSnapshot oSnapshot = await oDiskService.GetSnapshotAsync(bForceRefresh);
                await WriteJsonAsync(oContext, oSnapshot, DashboardJsonContext.Default.DiskSnapshot);
            }
            catch (Exception oException)
            {
                oLogger.Error("读取磁盘信息失败", oException);
                await WriteErrorAsync(oContext, StatusCodes.Status500InternalServerError, "读取磁盘信息失败", oException.Message);
            }
        });

        oApp.MapPost("/api/disks/mount", async oContext =>
        {
            string sIp = GetClientIp(oContext);
            if (oContext.Request.ContentLength is > MaxJsonBodyBytes)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status413PayloadTooLarge, "请求内容过大");
                return;
            }

            ConfigSnapshot oConfigSnapshot = oConfigService.Current;
            if (!oRateLimiter.TryAcquire(sIp, oConfigSnapshot.Config.TrafficControl))
            {
                oLogger.Warn($"IP {sIp} 触发流量控制，已拒绝挂载请求");
                oContext.Response.Headers["Retry-After"] = "1";
                await WriteErrorAsync(oContext, StatusCodes.Status429TooManyRequests, "请求过于频繁，请稍后重试");
                return;
            }

            MountRequest? oRequest;
            try
            {
                oRequest = await JsonSerializer.DeserializeAsync(
                    oContext.Request.Body,
                    DashboardJsonContext.Default.MountRequest,
                    oContext.RequestAborted);
            }
            catch (JsonException oException)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "请求 JSON 无效", oException.Message);
                return;
            }

            if (oRequest == null || string.IsNullOrWhiteSpace(oRequest.Device))
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "缺少设备路径");
                return;
            }

            MountOutcome oOutcome = await oMountService.MountAsync(
                oRequest.Device,
                oRequest.MountName,
                oAdminAuthService.IsAdmin(oContext),
                CancellationToken.None);
            SimpleResultDto oDto = new()
            {
                Success = oOutcome.Success,
                Message = oOutcome.Message,
                Detail = oOutcome.Output,
                MountPoint = oOutcome.MountPoint
            };

            await WriteJsonAsync(oContext, oDto, DashboardJsonContext.Default.SimpleResultDto);
        });

        oApp.MapPost("/api/disks/unmount", async oContext =>
        {
            if (!oAdminAuthService.IsAdmin(oContext))
            {
                await WriteErrorAsync(oContext, StatusCodes.Status403Forbidden, "卸载磁盘需要管理员模式，请先输入管理员密码");
                return;
            }

            string sIp = GetClientIp(oContext);
            if (oContext.Request.ContentLength is > MaxJsonBodyBytes)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status413PayloadTooLarge, "请求内容过大");
                return;
            }

            ConfigSnapshot oConfigSnapshot = oConfigService.Current;
            if (!oRateLimiter.TryAcquire(sIp, oConfigSnapshot.Config.TrafficControl, "unmount"))
            {
                oLogger.Warn($"IP {sIp} 触发流量控制，已拒绝卸载请求");
                oContext.Response.Headers["Retry-After"] = "1";
                await WriteErrorAsync(oContext, StatusCodes.Status429TooManyRequests, "请求过于频繁，请稍后重试");
                return;
            }

            DiskDetailRequest? oRequest;
            try
            {
                oRequest = await JsonSerializer.DeserializeAsync(
                    oContext.Request.Body,
                    DashboardJsonContext.Default.DiskDetailRequest,
                    oContext.RequestAborted);
            }
            catch (JsonException oException)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "请求 JSON 无效", oException.Message);
                return;
            }

            if (oRequest == null || string.IsNullOrWhiteSpace(oRequest.MountPoint))
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "缺少挂载点信息");
                return;
            }

            MountOutcome oOutcome = await oMountService.UnmountAsync(
                oRequest.Device,
                oRequest.MountPoint,
                CancellationToken.None);

            SimpleResultDto oDto = new()
            {
                Success = oOutcome.Success,
                Message = oOutcome.Message,
                Detail = oOutcome.Output,
                MountPoint = oOutcome.MountPoint
            };

            await WriteJsonAsync(oContext, oDto, DashboardJsonContext.Default.SimpleResultDto);
        });

        oApp.MapPost("/api/disks/detail", async oContext =>
        {
            if (oContext.Request.ContentLength is > MaxJsonBodyBytes)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status413PayloadTooLarge, "请求内容过大");
                return;
            }

            DiskDetailRequest? oRequest;
            try
            {
                oRequest = await JsonSerializer.DeserializeAsync(
                    oContext.Request.Body,
                    DashboardJsonContext.Default.DiskDetailRequest,
                    oContext.RequestAborted);
            }
            catch (JsonException oException)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "请求 JSON 无效", oException.Message);
                return;
            }

            if (oRequest == null ||
                (string.IsNullOrWhiteSpace(oRequest.Device) && string.IsNullOrWhiteSpace(oRequest.MountPoint)))
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "缺少设备或挂载点信息");
                return;
            }

            DiskDetailSnapshot oSnapshot = await oDiskDetailService.GetDetailAsync(oRequest, CancellationToken.None);
            await WriteJsonAsync(oContext, oSnapshot, DashboardJsonContext.Default.DiskDetailSnapshot);
        });

        oApp.MapGet("/api/processes", async oContext =>
        {
            if (!oAdminAuthService.IsAdmin(oContext))
            {
                await WriteErrorAsync(oContext, StatusCodes.Status403Forbidden, "进程管理需要管理员模式");
                return;
            }

            bool bForceRefresh = string.Equals(oContext.Request.Query["refresh"].ToString(), "1", StringComparison.Ordinal);
            ProcessListResponse oResponse = await oProcessService.GetAsync(bForceRefresh, oContext.RequestAborted);
            await WriteJsonAsync(oContext, oResponse, DashboardJsonContext.Default.ProcessListResponse);
        });

        oApp.MapPost("/api/processes/kill", async oContext =>
        {
            if (!oAdminAuthService.IsAdmin(oContext))
            {
                await WriteErrorAsync(oContext, StatusCodes.Status403Forbidden, "结束进程需要管理员模式");
                return;
            }

            if (oContext.Request.ContentLength is > MaxJsonBodyBytes)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status413PayloadTooLarge, "请求内容过大");
                return;
            }

            ProcessKillRequest? oRequest;
            try
            {
                oRequest = await JsonSerializer.DeserializeAsync(
                    oContext.Request.Body,
                    DashboardJsonContext.Default.ProcessKillRequest,
                    oContext.RequestAborted);
            }
            catch (JsonException oException)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "请求 JSON 无效", oException.Message);
                return;
            }

            ProcessKillResponse oResponse = oProcessService.Kill(oRequest?.Pids ?? new List<int>());
            await WriteJsonAsync(oContext, oResponse, DashboardJsonContext.Default.ProcessKillResponse);
        });

        oApp.MapGet("/api/network", async oContext =>
        {
            if (!oAdminAuthService.IsAdmin(oContext))
            {
                await WriteErrorAsync(oContext, StatusCodes.Status403Forbidden, "网络连接需要管理员模式");
                return;
            }

            bool bForceRefresh = string.Equals(oContext.Request.Query["refresh"].ToString(), "1", StringComparison.Ordinal);
            ConnectionListResponse oResponse = await oNetworkService.GetAsync(bForceRefresh, oContext.RequestAborted);
            await WriteJsonAsync(oContext, oResponse, DashboardJsonContext.Default.ConnectionListResponse);
        });

        oApp.MapGet("/api/filemonitors", async oContext =>
        {
            bool bForceRefresh = string.Equals(oContext.Request.Query["refresh"].ToString(), "1", StringComparison.Ordinal);
            FileMonitorListResponse oResponse = await oFileMonitorService.GetListAsync(bForceRefresh, oContext.RequestAborted);
            await WriteJsonAsync(oContext, oResponse, DashboardJsonContext.Default.FileMonitorListResponse);
        });

        oApp.MapPost("/api/filemonitors", async oContext =>
        {
            if (!oAdminAuthService.IsAdmin(oContext))
            {
                await WriteErrorAsync(oContext, StatusCodes.Status403Forbidden, "新增文件监控需要管理员模式");
                return;
            }

            if (oContext.Request.ContentLength is > MaxJsonBodyBytes)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status413PayloadTooLarge, "请求内容过大");
                return;
            }

            FileMonitorRequest? oRequest;
            try
            {
                oRequest = await JsonSerializer.DeserializeAsync(
                    oContext.Request.Body,
                    DashboardJsonContext.Default.FileMonitorRequest,
                    oContext.RequestAborted);
            }
            catch (JsonException oException)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "请求 JSON 无效", oException.Message);
                return;
            }

            (bool Success, string Message, string? Id) oResult = await oFileMonitorService.AddAsync(
                oRequest ?? new FileMonitorRequest(),
                oContext.RequestAborted);
            await WriteJsonAsync(
                oContext,
                new SimpleResultDto { Success = oResult.Success, Message = oResult.Message, Detail = oResult.Id },
                DashboardJsonContext.Default.SimpleResultDto,
                oResult.Success ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest);
        });

        oApp.MapDelete("/api/filemonitors/{id}", async oContext =>
        {
            if (!oAdminAuthService.IsAdmin(oContext))
            {
                await WriteErrorAsync(oContext, StatusCodes.Status403Forbidden, "删除文件监控需要管理员模式");
                return;
            }

            string sId = oContext.Request.RouteValues["id"]?.ToString() ?? string.Empty;
            bool bDeleted = await oFileMonitorService.DeleteAsync(sId, oContext.RequestAborted);
            await WriteJsonAsync(
                oContext,
                new SimpleResultDto { Success = bDeleted, Message = bDeleted ? "已删除监控对象" : "监控对象不存在" },
                DashboardJsonContext.Default.SimpleResultDto,
                bDeleted ? StatusCodes.Status200OK : StatusCodes.Status404NotFound);
        });

        oApp.MapGet("/api/filemonitors/{id}", async oContext =>
        {
            string sId = oContext.Request.RouteValues["id"]?.ToString() ?? string.Empty;
            bool bForceRefresh = string.Equals(oContext.Request.Query["refresh"].ToString(), "1", StringComparison.Ordinal);
            FileMonitorDetailResponse oResponse = await oFileMonitorService.GetDetailAsync(
                sId,
                bForceRefresh,
                oContext.RequestAborted);
            await WriteJsonAsync(oContext, oResponse, DashboardJsonContext.Default.FileMonitorDetailResponse);
        });

        oApp.MapGet("/api/devices", async oContext =>
        {
            bool bForceRefresh = string.Equals(oContext.Request.Query["refresh"].ToString(), "1", StringComparison.Ordinal);
            DeviceListResponse oResponse = await oDeviceService.GetAsync(bForceRefresh, oContext.RequestAborted);
            await WriteJsonAsync(oContext, oResponse, DashboardJsonContext.Default.DeviceListResponse);
        });

        oApp.MapGet("/api/users", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "用户管理需要管理员模式"))
            {
                return;
            }

            UserManagementResponse oResponse = await oLocalUserService.GetAsync(oContext.RequestAborted);
            await WriteJsonAsync(oContext, oResponse, DashboardJsonContext.Default.UserManagementResponse);
        });

        oApp.MapPost("/api/users", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "用户管理需要管理员模式"))
            {
                return;
            }

            UserMutationRequest? oRequest = await ReadJsonBodyAsync(oContext, DashboardJsonContext.Default.UserMutationRequest);
            if (oRequest == null)
            {
                return;
            }

            MutationOutcome oOutcome = await oLocalUserService.CreateUserAsync(oRequest, oContext.RequestAborted);
            await WriteMutationAsync(oContext, oOutcome);
        });

        oApp.MapPut("/api/users/{name}", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "用户管理需要管理员模式"))
            {
                return;
            }

            UserMutationRequest? oRequest = await ReadJsonBodyAsync(oContext, DashboardJsonContext.Default.UserMutationRequest);
            if (oRequest == null)
            {
                return;
            }

            string sName = oContext.Request.RouteValues["name"]?.ToString() ?? string.Empty;
            MutationOutcome oOutcome = await oLocalUserService.UpdateUserAsync(sName, oRequest, oContext.RequestAborted);
            await WriteMutationAsync(oContext, oOutcome);
        });

        oApp.MapDelete("/api/users/{name}", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "用户管理需要管理员模式"))
            {
                return;
            }

            string sName = oContext.Request.RouteValues["name"]?.ToString() ?? string.Empty;
            bool bRemoveHome = string.Equals(oContext.Request.Query["removeHome"].ToString(), "1", StringComparison.Ordinal);
            MutationOutcome oOutcome = await oLocalUserService.DeleteUserAsync(sName, bRemoveHome, oContext.RequestAborted);
            await WriteMutationAsync(oContext, oOutcome);
        });

        oApp.MapPost("/api/groups", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "用户管理需要管理员模式"))
            {
                return;
            }

            GroupMutationRequest? oRequest = await ReadJsonBodyAsync(oContext, DashboardJsonContext.Default.GroupMutationRequest);
            if (oRequest == null)
            {
                return;
            }

            MutationOutcome oOutcome = await oLocalUserService.CreateGroupAsync(oRequest, oContext.RequestAborted);
            await WriteMutationAsync(oContext, oOutcome);
        });

        oApp.MapPut("/api/groups/{name}", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "用户管理需要管理员模式"))
            {
                return;
            }

            GroupMutationRequest? oRequest = await ReadJsonBodyAsync(oContext, DashboardJsonContext.Default.GroupMutationRequest);
            if (oRequest == null)
            {
                return;
            }

            string sName = oContext.Request.RouteValues["name"]?.ToString() ?? string.Empty;
            MutationOutcome oOutcome = await oLocalUserService.UpdateGroupAsync(sName, oRequest, oContext.RequestAborted);
            await WriteMutationAsync(oContext, oOutcome);
        });

        oApp.MapDelete("/api/groups/{name}", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "用户管理需要管理员模式"))
            {
                return;
            }

            string sName = oContext.Request.RouteValues["name"]?.ToString() ?? string.Empty;
            MutationOutcome oOutcome = await oLocalUserService.DeleteGroupAsync(sName, oContext.RequestAborted);
            await WriteMutationAsync(oContext, oOutcome);
        });

        oApp.MapGet("/api/files", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "文件管理需要管理员模式"))
            {
                return;
            }

            string sPath = oContext.Request.Query["path"].ToString();
            FileListResponse oResponse = await oFileManagerService.GetAsync(sPath, oContext.RequestAborted);
            await WriteJsonAsync(oContext, oResponse, DashboardJsonContext.Default.FileListResponse);
        });

        oApp.MapGet("/api/files/download", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "文件下载需要管理员模式"))
            {
                return;
            }

            string sPath = oContext.Request.Query["path"].ToString();
            if (!oFileManagerService.TryGetDownloadFile(sPath, out string sFullPath, out string sFileName, out long lLength, out string? sError))
            {
                await WriteErrorAsync(oContext, StatusCodes.Status404NotFound, sError ?? "文件不存在");
                return;
            }

            string sAsciiName = new string(sFileName
                .Select(c => c >= 32 && c < 127 && c != '"' && c != '\\' ? c : '_')
                .ToArray());
            oContext.Response.StatusCode = StatusCodes.Status200OK;
            oContext.Response.ContentType = "application/octet-stream";
            oContext.Response.ContentLength = lLength;
            oContext.Response.Headers.CacheControl = "no-store";
            oContext.Response.Headers.ContentDisposition =
                $"attachment; filename=\"{sAsciiName}\"; filename*=UTF-8''{Uri.EscapeDataString(sFileName)}";

            try
            {
                await using FileStream oFile = new(
                    sFullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    64 * 1024,
                    useAsync: true);
                await oFile.CopyToAsync(oContext.Response.Body, 64 * 1024, oContext.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                // 客户端取消下载时无需记录为错误。
            }
        });

        oApp.MapPost("/api/files/delete", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "文件管理需要管理员模式"))
            {
                return;
            }

            FileDeleteRequest? oRequest = await ReadJsonBodyAsync(oContext, DashboardJsonContext.Default.FileDeleteRequest);
            if (oRequest == null)
            {
                return;
            }

            MutationOutcome oOutcome = await oFileManagerService.DeleteAsync(
                oRequest.Path,
                oRequest.Recursive,
                oContext.RequestAborted);
            await WriteMutationAsync(oContext, oOutcome);
        });

        oApp.MapPost("/api/files/permissions", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "文件管理需要管理员模式"))
            {
                return;
            }

            FilePermissionRequest? oRequest = await ReadJsonBodyAsync(oContext, DashboardJsonContext.Default.FilePermissionRequest);
            if (oRequest == null)
            {
                return;
            }

            MutationOutcome oOutcome = await oFileManagerService.SetPermissionsAsync(oRequest, oContext.RequestAborted);
            await WriteMutationAsync(oContext, oOutcome);
        });

        oApp.MapPost("/api/files/upload", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "文件管理需要管理员模式"))
            {
                return;
            }

            IHttpMaxRequestBodySizeFeature? oSizeFeature = oContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
            long? lUploadLimit = GetUploadLimitBytes(oConfigService);
            if (oSizeFeature != null && !oSizeFeature.IsReadOnly)
            {
                oSizeFeature.MaxRequestBodySize = lUploadLimit is long lLimit
                    ? (lLimit > long.MaxValue - UploadRequestOverheadBytes
                        ? long.MaxValue
                        : lLimit + UploadRequestOverheadBytes)
                    : long.MaxValue;
            }

            if (!oContext.Request.HasFormContentType)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "上传请求必须为 multipart/form-data");
                return;
            }

            IFormCollection oForm;
            try
            {
                oForm = await oContext.Request.ReadFormAsync(oContext.RequestAborted);
            }
            catch (Exception oException)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "读取上传内容失败", oException.Message);
                return;
            }

            List<IFormFile> lstFiles = oForm.Files.Where(o => o.Length > 0).ToList();
            if (lstFiles.Count == 0)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "请选择要上传的文件");
                return;
            }

            if (lUploadLimit is long lMaxUpload)
            {
                IFormFile? oTooLarge = lstFiles.FirstOrDefault(o => o.Length > lMaxUpload);
                if (oTooLarge != null)
                {
                    await WriteErrorAsync(
                        oContext,
                        StatusCodes.Status413PayloadTooLarge,
                        $"文件“{oTooLarge.FileName}”超过配置上传上限（{oConfigService.Current.Config.FileUploadSizeLimitGB.ToString("0.######", CultureInfo.InvariantCulture)} GB）");
                    return;
                }
            }

            string sDirectory = oForm["path"].ToString();
            bool bOverwrite = string.Equals(oForm["overwrite"].ToString(), "1", StringComparison.Ordinal);
            string sTaskId = Guid.NewGuid().ToString("N");
            string sStagingDirectory = oFileTaskQueue.CreateStagingDirectory(sTaskId);
            List<StagedUploadFile> lstStaged = new();
            try
            {
                foreach (IFormFile oFile in lstFiles)
                {
                    string sSafeName = Path.GetFileName(oFile.FileName);
                    if (string.IsNullOrWhiteSpace(sSafeName) || sSafeName is "." or ".." ||
                        sSafeName.Contains('/') || sSafeName.Contains('\\') || sSafeName.Contains('\0'))
                    {
                        await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, $"文件名无效：{oFile.FileName}");
                        return;
                    }

                    string sStagedPath = Path.Combine(sStagingDirectory, Guid.NewGuid().ToString("N") + ".upload");
                    await using (Stream oInput = oFile.OpenReadStream())
                    await using (FileStream oOutput = new(sStagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true))
                    {
                        await oInput.CopyToAsync(oOutput, 1024 * 1024, oContext.RequestAborted);
                    }

                    lstStaged.Add(new StagedUploadFile
                    {
                        TempPath = sStagedPath,
                        FileName = sSafeName,
                        Length = oFile.Length
                    });
                }
            }
            catch (Exception oException)
            {
                oFileTaskQueue.ReleaseStaging(sStagingDirectory);
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "暂存上传文件失败", oException.Message);
                return;
            }

            string sTaskIdResult = oFileTaskQueue.Enqueue(
                "upload",
                $"上传 {lstStaged.Count} 个文件到 {sDirectory}",
                async (oCancellationToken, oProgress) =>
                {
                    try
                    {
                        return await oFileManagerService.UploadStagedAsync(
                            lstStaged,
                            sDirectory,
                            bOverwrite,
                            oCancellationToken,
                            oProgress);
                    }
                    finally
                    {
                        oFileTaskQueue.ReleaseStaging(sStagingDirectory);
                    }
                },
                () => oFileTaskQueue.ReleaseStaging(sStagingDirectory),
                sTaskId);

            await WriteJsonAsync(
                oContext,
                new SimpleResultDto
                {
                    Success = true,
                    Message = $"已加入任务队列：上传 {lstStaged.Count} 个文件",
                    Detail = sTaskIdResult
                },
                DashboardJsonContext.Default.SimpleResultDto);
        });

        oApp.MapPost("/api/files/mkdir", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "文件管理需要管理员模式"))
            {
                return;
            }

            FileMkdirRequest? oRequest = await ReadJsonBodyAsync(oContext, DashboardJsonContext.Default.FileMkdirRequest);
            if (oRequest == null)
            {
                return;
            }

            MutationOutcome oOutcome = oFileManagerService.CreateDirectory(oRequest);
            await WriteMutationAsync(oContext, oOutcome);
        });

        oApp.MapPost("/api/files/copy", async oContext => await EnqueueFileOperationAsync(
            oContext,
            oAdminAuthService,
            oFileTaskQueue,
            "copy",
            "复制",
            DashboardJsonContext.Default.FileOperationRequest,
            (oRequest, oToken, oProgress) => oFileManagerService.CopyAsync(oRequest, false, oToken, oProgress)));

        oApp.MapPost("/api/files/move", async oContext => await EnqueueFileOperationAsync(
            oContext,
            oAdminAuthService,
            oFileTaskQueue,
            "move",
            "移动",
            DashboardJsonContext.Default.FileOperationRequest,
            (oRequest, oToken, oProgress) => oFileManagerService.CopyAsync(oRequest, true, oToken, oProgress)));

        oApp.MapPost("/api/files/archive", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "文件管理需要管理员模式"))
            {
                return;
            }

            FileArchiveRequest? oRequest = await ReadJsonBodyAsync(oContext, DashboardJsonContext.Default.FileArchiveRequest);
            if (oRequest == null)
            {
                return;
            }

            string sTaskId = oFileTaskQueue.Enqueue(
                "archive",
                $"打包 {oRequest.Paths.Count} 项",
                (oToken, oProgress) => oFileManagerService.ArchiveAsync(oRequest, oToken, oProgress));
            await WriteJsonAsync(
                oContext,
                new SimpleResultDto { Success = true, Message = "已加入打包任务队列", Detail = sTaskId },
                DashboardJsonContext.Default.SimpleResultDto);
        });

        oApp.MapPost("/api/files/extract", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "文件管理需要管理员模式"))
            {
                return;
            }

            FileExtractRequest? oRequest = await ReadJsonBodyAsync(oContext, DashboardJsonContext.Default.FileExtractRequest);
            if (oRequest == null)
            {
                return;
            }

            string sTaskId = oFileTaskQueue.Enqueue(
                "extract",
                $"解包 {Path.GetFileName(oRequest.Path)}",
                (oToken, oProgress) => oFileManagerService.ExtractAsync(oRequest, oToken, oProgress));
            await WriteJsonAsync(
                oContext,
                new SimpleResultDto { Success = true, Message = "已加入解包任务队列", Detail = sTaskId },
                DashboardJsonContext.Default.SimpleResultDto);
        });

        oApp.MapGet("/api/tasks", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "任务队列需要管理员模式"))
            {
                return;
            }

            await WriteJsonAsync(oContext, oFileTaskQueue.Get(), DashboardJsonContext.Default.FileTaskListResponse);
        });

        oApp.MapPost("/api/tasks/{id}/cancel", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "任务队列需要管理员模式"))
            {
                return;
            }

            string sId = oContext.Request.RouteValues["id"]?.ToString() ?? string.Empty;
            bool bCancelled = oFileTaskQueue.Cancel(sId);
            await WriteJsonAsync(
                oContext,
                new SimpleResultDto { Success = bCancelled, Message = bCancelled ? "已请求取消任务" : "任务不存在或已结束" },
                DashboardJsonContext.Default.SimpleResultDto,
                bCancelled ? StatusCodes.Status200OK : StatusCodes.Status404NotFound);
        });

        oApp.MapPost("/api/tasks/clear", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "任务队列需要管理员模式"))
            {
                return;
            }

            string sMode = oContext.Request.Query["mode"].ToString();
            int iCount = string.Equals(sMode, "all", StringComparison.OrdinalIgnoreCase)
                ? oFileTaskQueue.ClearAll()
                : oFileTaskQueue.ClearCompleted();
            await WriteJsonAsync(
                oContext,
                new SimpleResultDto { Success = true, Message = $"已清理 {iCount} 个任务" },
                DashboardJsonContext.Default.SimpleResultDto);
        });

        oApp.MapPost("/api/tasks/cleanup-staging", async oContext =>
        {
            if (!await EnsureAdminAsync(oContext, oAdminAuthService, "任务队列需要管理员模式"))
            {
                return;
            }

            int iRemoved = oFileTaskQueue.CleanupStaging();
            await WriteJsonAsync(
                oContext,
                new SimpleResultDto { Success = true, Message = $"已清理 {iRemoved} 个暂存目录" },
                DashboardJsonContext.Default.SimpleResultDto);
        });

        oApp.MapGet("/api/disks/usage", async oContext =>
        {
            if (!oAdminAuthService.IsAdmin(oContext))
            {
                await WriteErrorAsync(oContext, StatusCodes.Status403Forbidden, "占用分析需要管理员模式");
                return;
            }

            string sPath = oContext.Request.Query["path"].ToString();
            if (string.IsNullOrWhiteSpace(sPath))
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "缺少目录路径");
                return;
            }

            bool bForceRefresh = string.Equals(oContext.Request.Query["refresh"].ToString(), "1", StringComparison.Ordinal);
            DiskUsageSnapshot oResponse = await oDiskUsageService.GetAsync(
                sPath,
                bForceRefresh,
                oContext.RequestAborted);
            await WriteJsonAsync(oContext, oResponse, DashboardJsonContext.Default.DiskUsageSnapshot);
        });
    }

    private static long? GetUploadLimitBytes(ConfigService oConfigService)
    {
        double dGb = oConfigService.Current.Config.FileUploadSizeLimitGB;
        if (double.IsNaN(dGb) || double.IsInfinity(dGb) || dGb <= 0)
        {
            return null;
        }

        double dBytes = dGb * 1024d * 1024d * 1024d;
        return dBytes >= long.MaxValue ? long.MaxValue : (long)Math.Ceiling(dBytes);
    }

    private static async Task<bool> EnsureAdminAsync(HttpContext oContext, AdminAuthService oAuth, string sMessage)
    {
        if (oAuth.IsAdmin(oContext))
        {
            return true;
        }

        await WriteErrorAsync(oContext, StatusCodes.Status403Forbidden, sMessage);
        return false;
    }

    private static async Task<T?> ReadJsonBodyAsync<T>(HttpContext oContext, JsonTypeInfo<T> oTypeInfo)
        where T : class
    {
        if (oContext.Request.ContentLength is > MaxJsonBodyBytes)
        {
            await WriteErrorAsync(oContext, StatusCodes.Status413PayloadTooLarge, "请求内容过大");
            return null;
        }

        try
        {
            T? oValue = await JsonSerializer.DeserializeAsync(
                oContext.Request.Body,
                oTypeInfo,
                oContext.RequestAborted);
            if (oValue == null)
            {
                await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "请求 JSON 为空");
            }

            return oValue;
        }
        catch (JsonException oException)
        {
            await WriteErrorAsync(oContext, StatusCodes.Status400BadRequest, "请求 JSON 无效", oException.Message);
            return null;
        }
    }

    private static Task WriteMutationAsync(HttpContext oContext, MutationOutcome oOutcome)
    {
        SimpleResultDto oDto = new()
        {
            Success = oOutcome.Success,
            Message = oOutcome.Message,
            Detail = oOutcome.Detail
        };
        return WriteJsonAsync(
            oContext,
            oDto,
            DashboardJsonContext.Default.SimpleResultDto,
            oOutcome.Success ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest);
    }

    private static void TryDeleteDirectory(string sPath)
    {
        try
        {
            if (Directory.Exists(sPath))
            {
                Directory.Delete(sPath, recursive: true);
            }
        }
        catch
        {
            // ignored
        }
    }

    private static async Task EnqueueFileOperationAsync<T>(
        HttpContext oContext,
        AdminAuthService oAuth,
        FileTaskQueueService oTaskQueue,
        string sKind,
        string sVerb,
        JsonTypeInfo<T> oTypeInfo,
        Func<T, CancellationToken, IProgress<FileTaskProgress>, Task<string>> oOperation)
        where T : class
    {
        if (!await EnsureAdminAsync(oContext, oAuth, "文件管理需要管理员模式"))
        {
            return;
        }

        T? oRequest = await ReadJsonBodyAsync(oContext, oTypeInfo);
        if (oRequest == null)
        {
            return;
        }

        string sTaskId = oTaskQueue.Enqueue(
            sKind,
            sVerb,
            (oToken, oProgress) => oOperation(oRequest, oToken, oProgress));
        await WriteJsonAsync(
            oContext,
            new SimpleResultDto { Success = true, Message = $"已加入{sVerb}任务队列", Detail = sTaskId },
            DashboardJsonContext.Default.SimpleResultDto);
    }

    private static void MapAsset(WebApplication oApp, WebAssets oWebAssets, string sPrimaryPath)    {
        oApp.MapGet(sPrimaryPath, async oContext =>
        {
            string sRequestPath = oContext.Request.Path.Value ?? sPrimaryPath;
            if (!oWebAssets.TryGet(sRequestPath, out byte[] arrBytes, out string sContentType, out string sETag))
            {
                oContext.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            string? sIfNoneMatch = oContext.Request.Headers.IfNoneMatch;
            if (!string.IsNullOrWhiteSpace(sIfNoneMatch) && sIfNoneMatch.Split(',').Any(s => s.Trim() == sETag))
            {
                oContext.Response.StatusCode = StatusCodes.Status304NotModified;
                oContext.Response.Headers.ETag = sETag;
                return;
            }

            oContext.Response.ContentType = sContentType;
            oContext.Response.Headers.ETag = sETag;
            oContext.Response.Headers.CacheControl = "no-cache";
            oContext.Response.ContentLength = arrBytes.Length;
            await oContext.Response.Body.WriteAsync(arrBytes, oContext.RequestAborted);
        });
    }

    private static bool TryGetHistoryWindow(string sRange, out TimeSpan tsWindow)
    {
        switch (sRange)
        {
            case "10m":
                tsWindow = TimeSpan.FromMinutes(10);
                return true;
            case "1h":
                tsWindow = TimeSpan.FromHours(1);
                return true;
            case "1d":
                tsWindow = TimeSpan.FromDays(1);
                return true;
            case "3d":
                tsWindow = TimeSpan.FromDays(3);
                return true;
            case "1w":
                tsWindow = TimeSpan.FromDays(7);
                return true;
            default:
                tsWindow = TimeSpan.Zero;
                return false;
        }
    }

    private static Dictionary<string, string> NormalizeVariables(Dictionary<string, string>? dictSubmitted)
    {
        Dictionary<string, string> dictResult = new(StringComparer.Ordinal);
        if (dictSubmitted == null)
        {
            return dictResult;
        }

        foreach ((string sKey, string sValue) in dictSubmitted)
        {
            if (string.IsNullOrWhiteSpace(sKey) || sKey.Length > 64 || sValue.Length > 1024)
            {
                continue;
            }

            dictResult[sKey] = sValue;
        }

        return dictResult;
    }

    private static bool TryGetRouteInt(HttpContext oContext, string sKey, out int iValue)
    {
        iValue = 0;
        return oContext.Request.RouteValues.TryGetValue(sKey, out object? oRaw) &&
               int.TryParse(Convert.ToString(oRaw, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out iValue);
    }

    private static string GetClientIp(HttpContext oContext)
    {
        IPAddress? oAddress = oContext.Connection.RemoteIpAddress;
        if (oAddress == null)
        {
            return "unknown";
        }

        if (oAddress.IsIPv4MappedToIPv6)
        {
            oAddress = oAddress.MapToIPv4();
        }

        return oAddress.ToString();
    }

    private static string Truncate(string sValue, int iMaxLength)
    {
        if (sValue.Length <= iMaxLength)
        {
            return sValue;
        }

        return sValue[..iMaxLength] + Environment.NewLine + "[输出过长，已截断]";
    }

    private static string GetVersion()
    {
        return typeof(ApiEndpoints).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    }

    private static async Task WriteJsonAsync<T>(HttpContext oContext, T oValue, JsonTypeInfo<T> oTypeInfo, int iStatusCode = 200)
    {
        oContext.Response.StatusCode = iStatusCode;
        oContext.Response.ContentType = "application/json; charset=utf-8";
        oContext.Response.Headers.CacheControl = "no-store";
        await JsonSerializer.SerializeAsync(oContext.Response.Body, oValue, oTypeInfo, oContext.RequestAborted);
    }

    private static Task WriteErrorAsync(HttpContext oContext, int iStatusCode, string sError, string? sDetail = null)
    {
        ErrorDto oDto = new() { Error = sError, Detail = sDetail };
        return WriteJsonAsync(oContext, oDto, DashboardJsonContext.Default.ErrorDto, iStatusCode);
    }
}
