using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Win10Clean.Service.Ipc;

/// <summary>连接方的真实身份。由服务端从对方的进程令牌读取，不信任对方自报的任何信息。</summary>
internal sealed record ClientIdentity(int ProcessId, SecurityIdentifier UserSid, bool IsElevatedAdministrator);

internal static class ClientIdentityResolver
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;

    private const string ProfileListPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle hPipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(
        IntPtr processHandle,
        uint desiredAccess,
        out SafeAccessTokenHandle tokenHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        SafeAccessTokenHandle tokenHandle,
        int tokenInformationClass,
        out int tokenInformation,
        int tokenInformationLength,
        out int returnLength);

    private const int TokenElevationClass = 20;
    private const int TokenElevationSize = sizeof(int);

    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <summary>
    /// 读取令牌的“已提升”标志。只需要查询权限；WindowsPrincipal.IsInRole 要复制令牌，对别的进程常常被拒绝。
    /// 读不出来时返回 false，按未提权处理。
    /// </summary>
    private static bool IsTokenElevated(SafeAccessTokenHandle token)
    {
        if (GetTokenInformation(token, TokenElevationClass, out var elevated, TokenElevationSize, out _))
        {
            return elevated != 0;
        }

        return false;
    }

    /// <summary>取管道另一端进程的 PID。必须在读取任何数据之前调用，一个连接只对应一个客户端进程。</summary>
    public static bool TryGetClientProcessId(SafePipeHandle pipeHandle, out int processId)
    {
        if (GetNamedPipeClientProcessId(pipeHandle, out var pid))
        {
            processId = (int)pid;
            return processId > 0;
        }

        processId = 0;
        return false;
    }

    /// <summary>读取进程主令牌里的用户 SID，并判断它是不是已提权的管理员。任何一步失败都返回 null（拒绝连接）。</summary>
    public static ClientIdentity? Resolve(int processId)
    {
        if (processId <= 0)
        {
            return null;
        }

        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)processId);
        if (process == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            if (!OpenProcessToken(process, TOKEN_QUERY, out var token))
            {
                return null;
            }

            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            {
                var sid = identity.User;
                if (sid is null)
                {
                    return null;
                }

                // UAC 过滤后的令牌里 Administrators 是“仅拒绝”，提升标志能区分得出是否真的提了权。
                return new ClientIdentity(processId, sid, IsTokenElevated(token));
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }

    public static bool IsCurrentProcessElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return IsTokenElevated(identity.AccessToken);
    }

    /// <summary>
    /// 按用户 SID 查用户目录。服务以 SYSTEM 运行时，环境变量里的 USERPROFILE 是 SYSTEM 自己的，不能用。
    /// </summary>
    public static string? TryGetUserProfilePath(SecurityIdentifier sid)
    {
        try
        {
            using var profileList = Registry.LocalMachine.OpenSubKey(ProfileListPath);
            using var profile = profileList?.OpenSubKey(sid.Value);
            if (profile?.GetValue("ProfileImagePath") is not string raw || string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var expanded = Environment.ExpandEnvironmentVariables(raw);
            return string.IsNullOrWhiteSpace(expanded) ? null : expanded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return null;
        }
    }
}
