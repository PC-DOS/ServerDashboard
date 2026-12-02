using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using ServerDashboard.Logging;
using ServerDashboard.Security;

namespace ServerDashboard.Terminal;

/// <summary>管理员专用的行式 Web 终端；使用宿主 shell 的 stdin/stdout，不依赖前端 CDN。</summary>
public sealed class WebTerminalService
{
    private const int MaxMessageCharacters = 8192;
    private const string CwdMarker = "__DASH_CWD__";
    private const string CwdControlPrefix = "\u0001CWD:";
    private const string CwdControlSuffix = "\u0002";
    private readonly AppLogger oLogger;

    public WebTerminalService(AppLogger oLogger)
    {
        this.oLogger = oLogger;
    }

    public async Task HandleAsync(HttpContext oContext)
    {
        if (!oContext.WebSockets.IsWebSocketRequest)
        {
            oContext.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using WebSocket oSocket = await oContext.WebSockets.AcceptWebSocketAsync();
        using CancellationTokenSource oSessionCts = CancellationTokenSource.CreateLinkedTokenSource(oContext.RequestAborted);
        using SemaphoreSlim oSendLock = new(1, 1);
        bool bClosed = false;

        ProcessStartInfo oStartInfo;
        if (OperatingSystem.IsWindows())
        {
            oStartInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                WorkingDirectory = ServerDashboard.AppPaths.BaseDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            oStartInfo.ArgumentList.Add("/Q");
            oStartInfo.ArgumentList.Add("/D");
            oStartInfo.ArgumentList.Add("/K");
            oStartInfo.ArgumentList.Add("chcp 65001>nul");
        }
        else
        {
            oStartInfo = new ProcessStartInfo
            {
                FileName = "/bin/bash",
                WorkingDirectory = ServerDashboard.AppPaths.BaseDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            oStartInfo.ArgumentList.Add("--noprofile");
            oStartInfo.ArgumentList.Add("--norc");
        }

        using Process oProcess = new() { StartInfo = oStartInfo };
        try
        {
            oProcess.Start();
        }
        catch (Exception oException)
        {
            await SendCloseAsync(oSocket, oSendLock, $"无法启动终端进程：{oException.Message}", oSessionCts.Token);
            return;
        }

        oLogger.Info($"管理员打开网页终端，进程 PID {oProcess.Id}");

        _ = PumpAsync(oProcess.StandardOutput, oSocket, oSendLock, oSessionCts.Token, bParseCwd: true);
        _ = PumpAsync(oProcess.StandardError, oSocket, oSendLock, oSessionCts.Token, bParseCwd: false);
        _ = WatchAuthAsync(oContext, oSocket, oSendLock, oProcess, oSessionCts.Token);

        try
        {
            await SendTextAsync(
                oSocket,
                oSendLock,
                "Server Dashboard Web Terminal\r\n当前进程权限：" +
                (PrivilegeCheck.IsElevated() ? "管理员/root" : "当前用户") +
                "\r\n输入命令后按 Enter；关闭页面或退出管理员模式会结束会话。\r\n\r\n",
                oSessionCts.Token);

            if (!oProcess.HasExited)
            {
                await oProcess.StandardInput.WriteAsync(GetCwdCommand());
                await oProcess.StandardInput.FlushAsync();
            }

            byte[] arrBuffer = new byte[16 * 1024];
            while (!oSessionCts.IsCancellationRequested && oSocket.State == WebSocketState.Open)
            {
                using MemoryStream oMessage = new();
                WebSocketReceiveResult oResult;
                do
                {
                    oResult = await oSocket.ReceiveAsync(arrBuffer, oSessionCts.Token);
                    if (oResult.MessageType == WebSocketMessageType.Close)
                    {
                        bClosed = true;
                        return;
                    }

                    if (oMessage.Length + oResult.Count > MaxMessageCharacters * 4)
                    {
                        await SendTextAsync(oSocket, oSendLock, "[输入过长]\r\n", oSessionCts.Token);
                        oMessage.SetLength(0);
                        continue;
                    }

                    oMessage.Write(arrBuffer, 0, oResult.Count);
                }
                while (!oResult.EndOfMessage);

                string sCommand = Encoding.UTF8.GetString(oMessage.ToArray());
                if (sCommand.Length > MaxMessageCharacters)
                {
                    await SendTextAsync(oSocket, oSendLock, "[输入过长]\r\n", oSessionCts.Token);
                    continue;
                }

                AdminAuthService oAuth = oContext.RequestServices.GetRequiredService<AdminAuthService>();
                if (!oAuth.IsAdmin(oContext))
                {
                    await SendTextAsync(oSocket, oSendLock, "\r\n[管理员会话已失效，终端已关闭]\r\n", oSessionCts.Token);
                    try
                    {
                        await oSocket.CloseAsync(
                            WebSocketCloseStatus.PolicyViolation,
                            "admin session expired",
                            CancellationToken.None);
                    }
                    catch
                    {
                        // ignored
                    }

                    return;
                }

                if (!oProcess.HasExited)
                {
                    string sInput = sCommand.EndsWith('\n') ? sCommand : sCommand + "\n";
                    await oProcess.StandardInput.WriteAsync(sInput);
                    await oProcess.StandardInput.WriteAsync(GetCwdCommand());
                    await oProcess.StandardInput.FlushAsync();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // ignored
        }
        catch (WebSocketException)
        {
            // 客户端断开。
        }
        catch (Exception oException)
        {
            oLogger.Warn($"网页终端会话异常：{oException.Message}");
        }
        finally
        {
            oSessionCts.Cancel();
            try
            {
                if (!oProcess.HasExited)
                {
                    oProcess.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // ignored
            }

            try
            {
                await oProcess.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // ignored
            }

            try
            {
                if (oSocket.State == WebSocketState.Open && !bClosed)
                {
                    await oSocket.CloseAsync(
                        WebSocketCloseStatus.NormalClosure,
                        "terminal closed",
                        CancellationToken.None);
                }
            }
            catch
            {
                // ignored
            }

            oLogger.Info($"管理员网页终端已关闭，进程 PID {oProcess.Id}");
        }
    }

    private static string GetCwdCommand()
    {
        return OperatingSystem.IsWindows()
            ? "echo " + CwdMarker + "%CD%\r\n"
            : "printf '\\n" + CwdMarker + "%s\\n' \"$PWD\"\n";
    }

    private static async Task PumpAsync(
        StreamReader oReader,
        WebSocket oSocket,
        SemaphoreSlim oSendLock,
        CancellationToken oCancellationToken,
        bool bParseCwd)
    {
        try
        {
            while (!oCancellationToken.IsCancellationRequested)
            {
                string? sLine = await oReader.ReadLineAsync(oCancellationToken).ConfigureAwait(false);
                if (sLine == null)
                {
                    break;
                }

                if (bParseCwd)
                {
                    int iMarker = sLine.IndexOf(CwdMarker, StringComparison.Ordinal);
                    if (iMarker >= 0)
                    {
                        string sBefore = sLine[..iMarker];
                        string sCwd = sLine[(iMarker + CwdMarker.Length)..].Trim();
                        if (!string.IsNullOrEmpty(sBefore))
                        {
                            await SendTextAsync(oSocket, oSendLock, sBefore + "\n", oCancellationToken);
                        }

                        await SendTextAsync(
                            oSocket,
                            oSendLock,
                            CwdControlPrefix + sCwd + CwdControlSuffix,
                            oCancellationToken);
                        continue;
                    }
                }

                await SendTextAsync(oSocket, oSendLock, sLine + "\n", oCancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // ignored
        }
        catch
        {
            // 连接关闭或进程退出。
        }
    }

    private static async Task WatchAuthAsync(
        HttpContext oContext,
        WebSocket oSocket,
        SemaphoreSlim oSendLock,
        Process oProcess,
        CancellationToken oCancellationToken)
    {
        AdminAuthService oAuth = oContext.RequestServices.GetRequiredService<AdminAuthService>();
        try
        {
            while (!oCancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(20), oCancellationToken);
                if (!oAuth.IsAdmin(oContext))
                {
                    await SendTextAsync(oSocket, oSendLock, "\r\n[管理员会话已失效，终端已关闭]\r\n", oCancellationToken);
                    try
                    {
                        await oSocket.CloseAsync(
                            WebSocketCloseStatus.PolicyViolation,
                            "admin session expired",
                            CancellationToken.None);
                    }
                    catch
                    {
                        // ignored
                    }

                    try
                    {
                        if (!oProcess.HasExited)
                        {
                            oProcess.Kill(entireProcessTree: true);
                        }
                    }
                    catch
                    {
                        // ignored
                    }

                    return;
                }
            }
        }
        catch
        {
            // ignored
        }
    }

    private static async Task SendTextAsync(
        WebSocket oSocket,
        SemaphoreSlim oSendLock,
        string sText,
        CancellationToken oCancellationToken)
    {
        if (oSocket.State != WebSocketState.Open || string.IsNullOrEmpty(sText))
        {
            return;
        }

        byte[] arrBytes = Encoding.UTF8.GetBytes(sText);
        await oSendLock.WaitAsync(oCancellationToken);
        try
        {
            if (oSocket.State == WebSocketState.Open)
            {
                await oSocket.SendAsync(
                    arrBytes,
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    oCancellationToken);
            }
        }
        finally
        {
            oSendLock.Release();
        }
    }

    private static async Task SendCloseAsync(
        WebSocket oSocket,
        SemaphoreSlim oSendLock,
        string sMessage,
        CancellationToken oCancellationToken)
    {
        try
        {
            await SendTextAsync(oSocket, oSendLock, sMessage, oCancellationToken);
            await oSocket.CloseAsync(WebSocketCloseStatus.InternalServerError, "terminal error", CancellationToken.None);
        }
        catch
        {
            // ignored
        }
    }
}
