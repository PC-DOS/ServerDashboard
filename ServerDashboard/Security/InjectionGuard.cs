using System.Text;

namespace ServerDashboard.Security;

/// <summary>
/// 运维工具输入防注入检查：拒绝所有常见 Shell 元字符与控制字符。
/// 需要填写包含特殊字符内容时，应由管理员在 Config.cfg 中对具体工具显式启用 IsInjectionCheckBypassed。
/// </summary>
public static class InjectionGuard
{
    private const int MaxValueLength = 1024;

    private static readonly HashSet<char> DangerousCharacters = new()
    {
        ';', '&', '|', '$', '`', '<', '>', '"', '\'', '(', ')', '{', '}', '[', ']',
        '*', '?', '!', '~', '#', '%', '^', '\\', '\r', '\n'
    };

    public static bool TryValidate(string? sValue, out string sReason)
    {
        sReason = string.Empty;
        if (sValue == null)
        {
            return true;
        }

        if (sValue.Length > MaxValueLength)
        {
            sReason = $"输入内容过长（最大 {MaxValueLength} 字符）";
            return false;
        }

        foreach (char cChar in sValue)
        {
            if (char.IsControl(cChar) || cChar == '\u2028' || cChar == '\u2029')
            {
                sReason = "输入内容包含控制字符或换行";
                return false;
            }

            if (DangerousCharacters.Contains(cChar))
            {
                sReason = $"输入内容包含不允许的字符“{cChar}”";
                return false;
            }
        }

        return true;
    }

    /// <summary>替换命令中的 {变量} 占位符；只替换已定义的变量，未定义的保持原样。</summary>
    public static string Substitute(string sCommand, IReadOnlyDictionary<string, string> dictVariables)
    {
        if (string.IsNullOrEmpty(sCommand) || dictVariables.Count == 0)
        {
            return sCommand;
        }

        StringBuilder oBuilder = new(sCommand.Length + 32);
        int iIndex = 0;
        while (iIndex < sCommand.Length)
        {
            char cChar = sCommand[iIndex];
            if (cChar != '{')
            {
                oBuilder.Append(cChar);
                iIndex++;
                continue;
            }

            int iEnd = sCommand.IndexOf('}', iIndex + 1);
            if (iEnd < 0)
            {
                oBuilder.Append(cChar);
                iIndex++;
                continue;
            }

            string sName = sCommand[(iIndex + 1)..iEnd];
            if (dictVariables.TryGetValue(sName, out string? sValue))
            {
                oBuilder.Append(sValue);
                iIndex = iEnd + 1;
            }
            else
            {
                oBuilder.Append(cChar);
                iIndex++;
            }
        }

        return oBuilder.ToString();
    }

    /// <summary>
    /// 校验并规范化挂载点名称（不含 /mnt/ 前缀）。
    /// 只允许字母、数字、点、下划线与短横线，长度 1-64，禁止 . 与 ..。
    /// </summary>
    public static bool TryNormalizeMountName(string? sInput, out string sName, out string sReason)
    {
        sName = string.Empty;
        sReason = string.Empty;

        string sValue = (sInput ?? string.Empty).Trim();
        if (sValue.StartsWith("/mnt/", StringComparison.Ordinal))
        {
            sValue = sValue["/mnt/".Length..];
        }

        if (sValue.Length == 0)
        {
            sReason = "挂载点名称不能为空";
            return false;
        }

        if (sValue.Length > 64)
        {
            sReason = "挂载点名称不能超过 64 个字符";
            return false;
        }

        if (sValue is "." or "..")
        {
            sReason = "挂载点名称不合法";
            return false;
        }

        foreach (char cChar in sValue)
        {
            if (!(char.IsAsciiLetterOrDigit(cChar) || cChar == '.' || cChar == '_' || cChar == '-'))
            {
                sReason = $"挂载点名称包含非法字符“{cChar}”（只允许字母、数字、点、下划线和短横线）";
                return false;
            }
        }

        if (sValue.StartsWith('.') || sValue.StartsWith('-'))
        {
            sReason = "挂载点名称不能以点或短横线开头";
            return false;
        }

        sName = sValue;
        return true;
    }
}
