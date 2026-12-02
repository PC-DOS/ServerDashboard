using System.Diagnostics;
using System.Text;

namespace ServerDashboard.Services;

/// <summary>单条指令的执行结果。</summary>
public sealed class CommandResult
{
    public string Command { get; set; } = string.Empty;
    public int ExitCode { get; set; }
    public string Output { get; set; } = string.Empty;
    public bool TimedOut { get; set; }
    public bool Success => !TimedOut && ExitCode == 0;
}

/// <summary>
/// 在服务器上执行指令。通过 Shell 执行配置中定义的命令；
/// 输入变量在传入前已通过 InjectionGuard 校验（除非工具显式跳过）。
/// </summary>
public sealed class CommandRunner
{
    private const int MaxCaptureCharacters = 64 * 1024;

    public Task<CommandResult> RunShellCommandAsync(string sCommand, CancellationToken oCancellationToken = default)
    {
        return RunInternalAsync(sCommand, sCommand, null, 60, MaxCaptureCharacters, null, oCancellationToken);
    }

    public Task<CommandResult> RunDirectAsync(string sFileName, IReadOnlyList<string> lstArguments, CancellationToken oCancellationToken = default)
    {
        string sDisplayCommand = lstArguments.Count == 0
            ? sFileName
            : sFileName + " " + string.Join(' ', lstArguments.Select(QuoteForDisplay));
        return RunInternalAsync(sDisplayCommand, null, (sFileName, lstArguments), 30, MaxCaptureCharacters, null, oCancellationToken);
    }

    public Task<CommandResult> RunDirectWithInputAsync(
        string sFileName,
        IReadOnlyList<string> lstArguments,
        string sInput,
        CancellationToken oCancellationToken = default)
    {
        string sDisplayCommand = lstArguments.Count == 0
            ? sFileName
            : sFileName + " " + string.Join(' ', lstArguments.Select(QuoteForDisplay));
        return RunInternalAsync(sDisplayCommand, null, (sFileName, lstArguments), 30, MaxCaptureCharacters, sInput, oCancellationToken);
    }

    /// <summary>用于进程/连接/设备等可能产生较大 JSON 输出的只读采集。</summary>
    public Task<CommandResult> RunDirectLargeAsync(
        string sFileName,
        IReadOnlyList<string> lstArguments,
        CancellationToken oCancellationToken = default,
        int iMaxCaptureCharacters = 8 * 1024 * 1024)
    {
        string sDisplayCommand = lstArguments.Count == 0
            ? sFileName
            : sFileName + " " + string.Join(' ', lstArguments.Select(QuoteForDisplay));
        return RunInternalAsync(sDisplayCommand, null, (sFileName, lstArguments), 30, iMaxCaptureCharacters, null, oCancellationToken);
    }

    private async Task<CommandResult> RunInternalAsync(
        string sDisplayCommand,
        string? sShellCommand,
        (string FileName, IReadOnlyList<string> Arguments)? oDirect,
        int iTimeoutSeconds,
        int iMaxCaptureCharacters,
        string? sInput,
        CancellationToken oCancellationToken)
    {
        ProcessStartInfo oStartInfo = new()
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = sInput != null,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (oDirect != null)
        {
            oStartInfo.FileName = oDirect.Value.FileName;
            foreach (string sArgument in oDirect.Value.Arguments)
            {
                oStartInfo.ArgumentList.Add(sArgument);
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            oStartInfo.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            oStartInfo.ArgumentList.Add("/d");
            oStartInfo.ArgumentList.Add("/s");
            oStartInfo.ArgumentList.Add("/c");
            // 将控制台切换为 UTF-8，避免中文输出乱码。
            oStartInfo.ArgumentList.Add("chcp 65001>nul & " + (sShellCommand ?? string.Empty));
        }
        else
        {
            oStartInfo.FileName = "/bin/sh";
            oStartInfo.ArgumentList.Add("-c");
            oStartInfo.ArgumentList.Add(sShellCommand ?? string.Empty);
        }

        oStartInfo.Environment["TERM"] = "dumb";
        oStartInfo.Environment["NO_COLOR"] = "1";

        using Process oProcess = new() { StartInfo = oStartInfo };
        try
        {
            if (!oProcess.Start())
            {
                return new CommandResult
                {
                    Command = sDisplayCommand,
                    ExitCode = 127,
                    Output = "无法启动进程。"
                };
            }
        }
        catch (Exception oException)
        {
            return new CommandResult
            {
                Command = sDisplayCommand,
                ExitCode = 127,
                Output = $"无法启动进程：{oException.Message}"
            };
        }

        if (sInput != null)
        {
            try
            {
                await oProcess.StandardInput.WriteAsync(sInput).ConfigureAwait(false);
                await oProcess.StandardInput.FlushAsync().ConfigureAwait(false);
                oProcess.StandardInput.Close();
            }
            catch
            {
                // 输入失败时由进程退出码和输出反映。
            }
        }

        Task<string> oStdOutTask = ReadLimitedAsync(oProcess.StandardOutput, iMaxCaptureCharacters);
        Task<string> oStdErrTask = ReadLimitedAsync(oProcess.StandardError, iMaxCaptureCharacters);

        using CancellationTokenSource oTimeoutSource = CancellationTokenSource.CreateLinkedTokenSource(oCancellationToken);
        oTimeoutSource.CancelAfter(TimeSpan.FromSeconds(iTimeoutSeconds));

        bool bTimedOut = false;
        try
        {
            await oProcess.WaitForExitAsync(oTimeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            bTimedOut = !oCancellationToken.IsCancellationRequested;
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
                await oProcess.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
        }

        string sStdOut = await WaitForOutputAsync(oStdOutTask).ConfigureAwait(false);
        string sStdErr = await WaitForOutputAsync(oStdErrTask).ConfigureAwait(false);

        string sOutput = CombineOutput(sStdOut, sStdErr);
        int iExitCode;
        try
        {
            iExitCode = bTimedOut ? -1 : oProcess.ExitCode;
        }
        catch
        {
            iExitCode = -1;
        }

        if (bTimedOut)
        {
            sOutput = AppendLine(sOutput, $"[超时] 指令在 {iTimeoutSeconds} 秒内未完成，已终止。");
        }

        return new CommandResult
        {
            Command = sDisplayCommand,
            ExitCode = iExitCode,
            Output = Truncate(sOutput, iMaxCaptureCharacters),
            TimedOut = bTimedOut
        };
    }

    private static async Task<string> ReadLimitedAsync(StreamReader oReader, int iMaxCaptureCharacters)
    {
        char[] arrBuffer = new char[4096];
        StringBuilder oBuilder = new();
        while (true)
        {
            int iRead = await oReader.ReadAsync(arrBuffer.AsMemory(0, arrBuffer.Length)).ConfigureAwait(false);
            if (iRead <= 0)
            {
                break;
            }

            if (oBuilder.Length < iMaxCaptureCharacters)
            {
                int iRemaining = iMaxCaptureCharacters - oBuilder.Length;
                oBuilder.Append(arrBuffer, 0, Math.Min(iRead, iRemaining));
            }
        }

        return oBuilder.ToString();
    }

    private static async Task<string> WaitForOutputAsync(Task<string> oTask)
    {
        try
        {
            return await oTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string CombineOutput(string sStdOut, string sStdErr)
    {
        string sOut = sStdOut.TrimEnd();
        string sErr = sStdErr.TrimEnd();
        if (string.IsNullOrEmpty(sErr))
        {
            return sOut;
        }

        if (string.IsNullOrEmpty(sOut))
        {
            return "[stderr] " + sErr;
        }

        return sOut + Environment.NewLine + "[stderr] " + sErr;
    }

    private static string AppendLine(string sText, string sLine)
    {
        return string.IsNullOrEmpty(sText) ? sLine : sText + Environment.NewLine + sLine;
    }

    private static string Truncate(string sText, int iMaxLength)
    {
        if (sText.Length <= iMaxLength)
        {
            return sText;
        }

        return sText[..iMaxLength] + Environment.NewLine + "[输出过长，已截断]";
    }

    private static string QuoteForDisplay(string sArgument)
    {
        return sArgument.Contains(' ') ? $"\"{sArgument}\"" : sArgument;
    }
}
