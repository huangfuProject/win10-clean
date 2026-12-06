using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.VisualBasic.FileIO;
using Win10Clean.Core.Formatting;

namespace Win10Clean.App.Modules.Uninstaller;

/// <summary>卸载前的判断：用哪个程序卸载、哪些目录属于这个程序。</summary>
public sealed record UninstallPlan(
    string? UninstallerPath,
    string Arguments,
    IReadOnlyList<string> Directories,
    bool UninstallerExists);

/// <summary>卸载后剩下的东西。<see cref="IsDirectory"/> 为 false 时是一个单独的文件。</summary>
public sealed record ResidualItem(string Path, long Bytes, bool IsDirectory)
{
    public string SizeText => ByteSize.Format(Bytes);
}

/// <summary>一次卸载的结果。</summary>
public sealed record UninstallOutcome(
    bool Started,
    IReadOnlyList<string> StoppedProcesses,
    IReadOnlyList<string> BlockedProcesses,
    IReadOnlyList<ResidualItem> Residuals,
    IReadOnlyList<string> UserDataPaths,
    bool RegistrationRemains,
    string? Error);

public interface IProgramUninstallService
{
    /// <summary>卸载前先看清楚：卸载程序在不在、涉及哪些目录。</summary>
    UninstallPlan Plan(InstalledProgram program);

    /// <summary>关掉正在运行的进程，启动自带卸载程序，等它结束，再检查残留。</summary>
    Task<UninstallOutcome> UninstallAsync(InstalledProgram program, IProgress<string>? progress, CancellationToken ct);

    /// <summary>把残留移入回收站。删不掉的路径原样返回，由用户自己处理。</summary>
    (IReadOnlyList<string> Deleted, IReadOnlyList<string> Failed) Delete(IReadOnlyList<ResidualItem> items);
}

/// <summary>
/// 卸载一个程序：先停掉它的进程（否则卸载程序会被占用、任务管理器里也还留着），
/// 再启动它自带的卸载向导，最后检查安装目录、用户数据目录和卸载登记有没有留下。
/// </summary>
public sealed class ProgramUninstallService : IProgramUninstallService
{
    private static readonly TimeSpan RegistrationWait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(1200);

    private static string MsiexecPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe");

    public UninstallPlan Plan(InstalledProgram program)
    {
        var directories = CandidateDirectories(program);
        var (path, arguments, exists) = ResolveUninstaller(program, directories);
        return new UninstallPlan(path, arguments, directories, exists);
    }

    public async Task<UninstallOutcome> UninstallAsync(InstalledProgram program, IProgress<string>? progress, CancellationToken ct)
    {
        var plan = Plan(program);

        var (stopped, blocked) = StopProcesses(plan.Directories, ct);
        if (stopped.Count > 0)
        {
            progress?.Report($"已关闭 {stopped.Count} 个正在运行的进程，正在启动卸载向导…");
        }

        if (!plan.UninstallerExists)
        {
            return new UninstallOutcome(
                Started: false,
                stopped,
                blocked,
                DetectResiduals(program, plan),
                DetectUserData(program, plan),
                InstalledProgramService.RegistrationExists(program),
                Error: "这个程序的卸载程序已经不在了。");
        }

        Process? process;
        try
        {
            progress?.Report("正在启动卸载向导，请在弹出的窗口里完成卸载…");
            process = Process.Start(new ProcessStartInfo
            {
                FileName = plan.UninstallerPath!,
                Arguments = plan.Arguments,
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or ObjectDisposedException)
        {
            return new UninstallOutcome(
                Started: false,
                stopped,
                blocked,
                DetectResiduals(program, plan),
                DetectUserData(program, plan),
                InstalledProgramService.RegistrationExists(program),
                Error: ex is Win32Exception { NativeErrorCode: 1223 }
                    ? "已取消，或者没有权限启动卸载程序。"
                    : "无法启动这个程序的卸载程序。");
        }

        if (process is null)
        {
            return new UninstallOutcome(false, stopped, blocked, [], [], InstalledProgramService.RegistrationExists(program), "无法启动这个程序的卸载程序。");
        }

        using (process)
        {
            await WaitForExitAsync(process, ct).ConfigureAwait(false);

            // 有些卸载向导只是把工作交给子进程就退出，用“登记消失”作为完成的信号。
            if (InstalledProgramService.RegistrationExists(program))
            {
                progress?.Report("卸载向导已关闭，正在等它把文件清理完…");
                await WaitForRegistrationRemovalAsync(program, plan, ct).ConfigureAwait(false);
            }

            await Task.Delay(SettleDelay, ct).ConfigureAwait(false);
        }

        // 卸载程序偶尔会留下后台进程，等它收尾之后再清一次。
        var (stoppedAfter, blockedAfter) = StopProcesses(plan.Directories, ct);
        if (stoppedAfter.Count > 0)
        {
            progress?.Report($"卸载完成后又关闭了 {stoppedAfter.Count} 个残留进程…");
        }

        return new UninstallOutcome(
            Started: true,
            [.. stopped, .. stoppedAfter],
            [.. blocked, .. blockedAfter],
            DetectResiduals(program, plan),
            DetectUserData(program, plan),
            InstalledProgramService.RegistrationExists(program),
            Error: null);
    }

    public (IReadOnlyList<string> Deleted, IReadOnlyList<string> Failed) Delete(IReadOnlyList<ResidualItem> items)
    {
        var deleted = new List<string>();
        var failed = new List<string>();

        foreach (var item in items)
        {
            try
            {
                if (item.IsDirectory)
                {
                    FileSystem.DeleteDirectory(item.Path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
                }
                else
                {
                    FileSystem.DeleteFile(item.Path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
                }

                deleted.Add(item.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or InvalidOperationException)
            {
                failed.Add(item.Path);
            }
            catch (OperationCanceledException)
            {
                failed.Add(item.Path);
            }
        }

        return (deleted, failed);
    }

    /// <summary>
    /// 找出这个程序的地盘。优先用登记的安装目录；没有登记时才退一步用卸载程序或图标所在的目录。
    /// 一次只认一个目录，避免把卸载程序自己所在的公共目录也算成安装目录。
    /// </summary>
    private static IReadOnlyList<string> CandidateDirectories(InstalledProgram program)
    {
        var fromLocation = SafeDirectory(program.InstallLocation);
        if (fromLocation is not null)
        {
            return [fromLocation];
        }

        if (!string.IsNullOrWhiteSpace(program.UninstallString))
        {
            var (fileName, _) = InstalledProgramService.SplitCommand(program.UninstallString);
            var expanded = ExpandPath(fileName);
            if (expanded is not null && File.Exists(expanded) && SafeDirectory(Path.GetDirectoryName(expanded)) is { } fromUninstaller)
            {
                return [fromUninstaller];
            }
        }

        if (!string.IsNullOrWhiteSpace(program.DisplayIcon))
        {
            var icon = program.DisplayIcon.Trim();
            var comma = icon.LastIndexOf(',');
            if (comma > 0 && int.TryParse(icon[(comma + 1)..].Trim(), out _))
            {
                icon = icon[..comma];
            }

            var expanded = ExpandPath(icon);
            if (expanded is not null)
            {
                var candidate = File.Exists(expanded) ? Path.GetDirectoryName(expanded) : expanded;
                if (SafeDirectory(candidate) is { } fromIcon)
                {
                    return [fromIcon];
                }
            }
        }

        return [];
    }

    private static string? SafeDirectory(string? candidate)
    {
        var expanded = ExpandPath(candidate);
        if (expanded is null || !Directory.Exists(expanded))
        {
            return null;
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
        return IsSafeDirectory(full) ? full : null;
    }

    /// <summary>盘符根目录、系统目录、用户目录这些共享位置绝不能整个当成“程序的安装目录”。</summary>
    private static bool IsSafeDirectory(string path)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        var full = Path.TrimEndingDirectorySeparator(path);
        var relative = full[root.Length..];
        if (relative.Length == 0)
        {
            return false;
        }

        foreach (var blocked in BlockedRoots())
        {
            if (string.Equals(full, blocked, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<string> BlockedRoots()
    {
        foreach (var folder in new[]
                 {
                     Environment.SpecialFolder.Windows,
                     Environment.SpecialFolder.System,
                     Environment.SpecialFolder.ProgramFiles,
                     Environment.SpecialFolder.ProgramFilesX86,
                     Environment.SpecialFolder.CommonApplicationData,
                     Environment.SpecialFolder.UserProfile,
                     Environment.SpecialFolder.LocalApplicationData,
                     Environment.SpecialFolder.ApplicationData,
                     Environment.SpecialFolder.Desktop,
                     Environment.SpecialFolder.MyDocuments,
                 })
        {
            var path = Environment.GetFolderPath(folder);
            if (path.Length > 0)
            {
                yield return Path.TrimEndingDirectorySeparator(path);
            }
        }
    }

    private static string? ExpandPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var text = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        return text.Length == 0 ? null : text;
    }

    private static (string? Path, string Arguments, bool Exists) ResolveUninstaller(InstalledProgram program, IReadOnlyList<string> directories)
    {
        if (string.IsNullOrWhiteSpace(program.UninstallString))
        {
            return (null, string.Empty, false);
        }

        var (fileName, arguments) = InstalledProgramService.SplitCommand(program.UninstallString);
        var expanded = ExpandPath(fileName);
        if (expanded is null)
        {
            return (null, string.Empty, false);
        }

        // 登记成 .msi 文件时用 msiexec /x 卸载。
        if (expanded.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
        {
            return File.Exists(expanded) && File.Exists(MsiexecPath)
                ? (MsiexecPath, $"/x \"{expanded}\"", true)
                : (expanded, string.Empty, false);
        }

        // msiexec 的卸载命令有时写成 /i（安装或修改），卸载要改成 /x。
        if (string.Equals(Path.GetFileName(expanded), "msiexec.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!File.Exists(expanded) && !File.Exists(MsiexecPath))
            {
                return (expanded, arguments, false);
            }

            var exe = File.Exists(expanded) ? expanded : MsiexecPath;
            if (arguments.StartsWith("/i", StringComparison.OrdinalIgnoreCase))
            {
                arguments = "/x" + arguments[2..];
            }

            return (exe, arguments, true);
        }

        if (File.Exists(expanded))
        {
            return (expanded, arguments, true);
        }

        // 少数程序只登记了文件名，到安装目录里找同名文件。
        if (!Path.IsPathRooted(expanded))
        {
            foreach (var directory in directories)
            {
                var candidate = Path.Combine(directory, expanded);
                if (File.Exists(candidate))
                {
                    return (candidate, arguments, true);
                }
            }
        }

        return (expanded, arguments, false);
    }

    private static async Task<bool> WaitForExitAsync(Process process, CancellationToken ct)
    {
        try
        {
            // 提权后的卸载程序不允许普通权限的进程等待，等不到就转为轮询卸载登记。
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// 卸载向导退出后等它把登记删掉。向导常常只是把活交给子进程，所以不能只看进程：
    /// 登记消失、或者安装目录里已经没有它的进程在跑，就当作收尾完成。
    /// </summary>
    private static async Task WaitForRegistrationRemovalAsync(InstalledProgram program, UninstallPlan plan, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var quietChecks = 0;
        while (stopwatch.Elapsed < RegistrationWait && InstalledProgramService.RegistrationExists(program))
        {
            await Task.Delay(700, ct).ConfigureAwait(false);

            var busy = plan.Directories.Count > 0 && HasRunningProcess(plan.Directories);
            quietChecks = busy ? 0 : quietChecks + 1;
            if (quietChecks >= 3)
            {
                // 没有进程在跑了，登记还留着也只是残留，交给后面的“清除登记”处理。
                return;
            }
        }
    }

    private static bool HasRunningProcess(IReadOnlyList<string> directories)
    {
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                string? path;
                try
                {
                    path = process.MainModule?.FileName;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    continue;
                }

                if (path is not null && directories.Any(directory => IsUnder(path, directory)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static (List<string> Stopped, List<string> Blocked) StopProcesses(IReadOnlyList<string> directories, CancellationToken ct)
    {
        var stopped = new List<string>();
        var blocked = new List<string>();
        if (directories.Count == 0)
        {
            return (stopped, blocked);
        }

        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return (stopped, blocked);
        }

        foreach (var process in processes)
        {
            using (process)
            {
                ct.ThrowIfCancellationRequested();
                if (process.Id == Environment.ProcessId)
                {
                    continue;
                }

                string? path;
                try
                {
                    path = process.MainModule?.FileName;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    // 别的用户的进程、位数不同的进程读不到路径，跳过。
                    continue;
                }

                if (path is null || !directories.Any(directory => IsUnder(path, directory)))
                {
                    continue;
                }

                var name = process.ProcessName;
                try
                {
                    if (process.CloseMainWindow())
                    {
                        process.WaitForExit(3000);
                    }

                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(5000);
                    }

                    stopped.Add(name);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
                {
                    blocked.Add(name);
                }
            }
        }

        return (stopped, blocked);
    }

    private static bool IsUnder(string path, string directory)
    {
        var prefix = Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>安装目录没删干净就算残留；空目录也列出来，方便用户自己确认。</summary>
    private static IReadOnlyList<ResidualItem> DetectResiduals(InstalledProgram program, UninstallPlan plan)
    {
        var residuals = new List<ResidualItem>();
        foreach (var directory in plan.Directories)
        {
            if (!Directory.Exists(directory))
            {
                continue;
            }

            var (bytes, files) = Measure(directory);
            if (files == 0 && !HasEntries(directory))
            {
                residuals.Add(new ResidualItem(directory, 0, true));
                continue;
            }

            residuals.Add(new ResidualItem(directory, bytes, true));
        }

        return residuals;
    }

    /// <summary>用户数据目录里同名的文件夹：只提示、不自动删除，里面可能是存档和配置。</summary>
    private static IReadOnlyList<string> DetectUserData(InstalledProgram program, UninstallPlan plan)
    {
        var names = new List<string>();
        foreach (var directory in plan.Directories)
        {
            var leaf = Path.GetFileName(directory);
            if (leaf.Length >= 2)
            {
                names.Add(leaf);
            }
        }

        if (program.Name.Length >= 2)
        {
            names.Add(program.Name);
        }

        var candidates = new List<string>();
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        };

        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var root in roots)
            {
                if (root.Length == 0 || name.IndexOfAny(['\\', '/', ':']) >= 0)
                {
                    continue;
                }

                var path = Path.Combine(root, name);
                if (!Directory.Exists(path))
                {
                    continue;
                }

                if (plan.Directories.Any(directory => string.Equals(directory, path, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (!candidates.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(path);
                }
            }
        }

        return candidates;
    }

    private static bool HasEntries(string directory)
    {
        try
        {
            using var enumerator = Directory.EnumerateFileSystemEntries(directory).GetEnumerator();
            return enumerator.MoveNext();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return true;
        }
    }

    private static (long Bytes, long Files) Measure(string directory)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        long bytes = 0, files = 0;
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", options))
            {
                bytes += file.Length;
                if (++files >= 200_000)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // 读不全就按已经读到的算。
        }

        return (bytes, files);
    }
}
