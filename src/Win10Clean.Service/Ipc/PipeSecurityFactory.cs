using System.Security.Principal;
using System.Text;

namespace Win10Clean.Service.Ipc;

/// <summary>
/// 管道的访问控制（以 SDDL 描述）。SYSTEM 和管理员完全控制，本机普通用户组可读写，界面进程以普通权限连接。
/// 普通用户只能发起“按类别清理”的请求，系统级类别还要求调用方已提权，见 RequestDispatcher。
/// </summary>
internal static class PipeSecurityFactory
{
    public static string CreateSddl()
    {
        // GA = 完全访问；GRGW = 读+写。管道会把这些通用权限映射成对应的管道权限。
        var builder = new StringBuilder("D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;BU)");

        // 从控制台调试时创建管道的是当前用户，显式给它完全控制。
        using var current = WindowsIdentity.GetCurrent();
        if (current.User is { } currentSid && !currentSid.IsWellKnown(WellKnownSidType.LocalSystemSid))
        {
            builder.Append("(A;;GA;;;").Append(currentSid.Value).Append(')');
        }

        return builder.ToString();
    }
}
