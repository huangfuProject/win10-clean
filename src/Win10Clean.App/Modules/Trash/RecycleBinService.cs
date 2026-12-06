using System.Runtime.InteropServices;

namespace Win10Clean.App.Modules.Trash;

public sealed record RecycleBinInfo(string Drive, long Bytes, long Items);

public interface IRecycleBinService
{
    /// <summary>查询所有本地磁盘的回收站，只返回非空的。</summary>
    IReadOnlyList<RecycleBinInfo> Query();

    /// <summary>清空指定磁盘的回收站。回收站属于当前用户，不需要管理员权限。</summary>
    bool TryEmpty(string drive, IntPtr ownerWindow, out string? error);
}

public sealed class RecycleBinService : IRecycleBinService
{
    private const uint SHERB_NOCONFIRMATION = 0x0001;
    private const uint SHERB_NOPROGRESSUI = 0x0002;
    private const uint SHERB_NOSOUND = 0x0004;

    // 在 64 位进程里这个结构体的大小是 24 字节（int 后面有 4 字节对齐）。
    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", EntryPoint = "SHQueryRecycleBinW", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string pszRootPath, ref SHQUERYRBINFO piSHQueryRBInfo);

    [DllImport("shell32.dll", EntryPoint = "SHEmptyRecycleBinW", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string pszRootPath, uint dwFlags);

    public IReadOnlyList<RecycleBinInfo> Query()
    {
        var result = new List<RecycleBinInfo>();
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result;
        }

        foreach (var drive in drives)
        {
            try
            {
                if (!drive.IsReady || (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable))
                {
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            // 这个磁盘上从来没有回收站时会返回失败，按“空”处理。
            if (SHQueryRecycleBin(drive.Name, ref info) < 0)
            {
                continue;
            }

            var bytes = Math.Max(0, info.i64Size);
            var items = Math.Max(0, info.i64NumItems);
            if (bytes > 0 || items > 0)
            {
                result.Add(new RecycleBinInfo(drive.Name, bytes, items));
            }
        }

        return result;
    }

    public bool TryEmpty(string drive, IntPtr ownerWindow, out string? error)
    {
        var result = SHEmptyRecycleBin(
            ownerWindow,
            drive,
            SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);

        if (result < 0)
        {
            error = result == unchecked((int)0x80004005)
                ? "操作已取消。"
                : "无法清空这个磁盘的回收站，可能有文件正在被使用。";
            return false;
        }

        error = null;
        return true;
    }
}
