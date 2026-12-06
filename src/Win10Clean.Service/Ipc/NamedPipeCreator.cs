using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Win10Clean.Service.Ipc;

/// <summary>
/// 用原生 CreateNamedPipe 创建带安全描述符的服务端管道，再包装成 NamedPipeServerStream。
/// .NET 自带的 NamedPipeServerStream 构造函数不能指定访问控制，所以这里直接调用系统接口。
/// </summary>
internal static class NamedPipeCreator
{
    private const uint FileFlagFirstPipeInstance = 0x0008_0000;
    private const uint FileFlagOverlapped = 0x4000_0000;

    private const uint PipeAccessDuplex = 0x0000_0003;
    private const uint PipeTypeByte = 0x0000_0000;
    private const uint PipeReadModeByte = 0x0000_0000;
    private const uint PipeRejectRemoteClients = 0x0000_0008;

    public static NamedPipeServerStream Create(string pipeName, int maxInstances, string securityDescriptor, bool mustBeFirstInstance)
    {
        var openMode = PipeAccessDuplex | FileFlagOverlapped;
        if (mustBeFirstInstance)
        {
            // 管道已经存在时直接失败，避免其他进程抢先创建同名管道。
            openMode |= FileFlagFirstPipeInstance;
        }

        var pipeMode = PipeTypeByte | PipeReadModeByte | PipeRejectRemoteClients;
        var fullPipeName = $@"\\.\pipe\{pipeName}";

        var securityAttributes = CreateSecurityAttributes(securityDescriptor);
        try
        {
            var handle = CreateNamedPipeW(
                fullPipeName,
                openMode,
                pipeMode,
                (uint)maxInstances,
                nOutBufferSize: 0,
                nInBufferSize: 0,
                nDefaultTimeOut: 0,
                ref securityAttributes);

            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException($"无法创建命名管道（错误码 {error}）。", MakeHResult(error));
            }

            try
            {
                // 句柄带 FILE_FLAG_OVERLAPPED，客户端尚未连接。
                return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        finally
        {
            if (securityAttributes.lpSecurityDescriptor != IntPtr.Zero)
            {
                _ = LocalFree(securityAttributes.lpSecurityDescriptor);
            }
        }
    }

    private static SECURITY_ATTRIBUTES CreateSecurityAttributes(string securityDescriptor)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(securityDescriptor, SddlRevision, out var descriptor, out _))
        {
            var error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error, "管道的访问控制描述无效。");
        }

        return new SECURITY_ATTRIBUTES { nLength = (uint)Marshal.SizeOf<SECURITY_ATTRIBUTES>(), lpSecurityDescriptor = descriptor };
    }

    private static int MakeHResult(int error) => unchecked((int)0x8007_0000) | (error & 0xFFFF);

    private const uint SddlRevision = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public uint nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(
        string lpName,
        uint dwOpenMode,
        uint dwPipeMode,
        uint nMaxInstances,
        uint nOutBufferSize,
        uint nInBufferSize,
        uint nDefaultTimeOut,
        ref SECURITY_ATTRIBUTES lpSecurityAttributes);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string sddl,
        uint revision,
        out IntPtr securityDescriptor,
        out uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr handle);
}
