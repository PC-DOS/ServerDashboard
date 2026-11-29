using System.Runtime.InteropServices;
using System.Security.Principal;

namespace ServerDashboard.Security;

/// <summary>启动时检查进程是否具有管理员/root 权限，并缓存结果。</summary>
public static class PrivilegeCheck
{
    private static bool? bCachedResult;

    [DllImport("libc", SetLastError = true)]
    private static extern uint geteuid();

    public static bool IsElevated()
    {
        bCachedResult ??= DetectElevated();
        return bCachedResult.Value;
    }

    private static bool DetectElevated()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using WindowsIdentity oIdentity = WindowsIdentity.GetCurrent();
                WindowsPrincipal oPrincipal = new(oIdentity);
                return oPrincipal.IsInRole(WindowsBuiltInRole.Administrator);
            }

            if (OperatingSystem.IsLinux())
            {
                return geteuid() == 0;
            }
        }
        catch
        {
            // ignored
        }

        return false;
    }
}
