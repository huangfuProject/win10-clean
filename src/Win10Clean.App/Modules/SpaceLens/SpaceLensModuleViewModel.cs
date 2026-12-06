using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Win10Clean.App.ViewModels;
using Win10Clean.Core.Scanning;

namespace Win10Clean.App.Modules.SpaceLens;

public sealed record SpaceRoot(string Path, string DisplayName);

/// <summary>“空间透镜”模块：用同心圆图看清一个磁盘或文件夹里谁占了空间，可以直接清理。</summary>
public sealed partial class SpaceLensModuleViewModel(ISpaceLensService service) : ModuleViewModelBase(
    title: "空间透镜",
    shortDescription: "看清磁盘空间被谁占用",
    description: "选择一个磁盘或文件夹，空间透镜会画出一圈圈的同心圆：由内向外是目录层级，扇区越大占用的空间越多。点击扇形可以放大看下一层，选中的目录或文件可以移入回收站。",
    glyph: "\uE721")
{
    public ObservableCollection<SpaceRoot> Roots { get; } = new(RootDiscovery.Value.Roots);

    /// <summary>从扫描根目录到当前选中节点的路径，最后一项是当前节点。</summary>
    public ObservableCollection<SpaceNode> Breadcrumb { get; } = [];

    /// <summary>当前选中节点里最大的几项。</summary>
    public ObservableCollection<SpaceNode> Details { get; } = [];

    public override object ListContent => this;

    // 这个模块的删除通过右侧的“移入回收站”按钮完成，大按钮只负责扫描。
    protected override bool HasCleanableSelection => false;

    protected override string SelectedSummary => string.Empty;

    protected override string ScanCaption => "扫描";

    [ObservableProperty]
    private SpaceRoot? _selectedRoot = RootDiscovery.Value.Default;

    [ObservableProperty]
    private SpaceNode? _lensRoot;

    [ObservableProperty]
    private SpaceNode? _selectedNode;

    [ObservableProperty]
    private SpaceNode? _hoveredNode;

    [ObservableProperty]
    private string _hoverText = string.Empty;

    /// <summary>可选的扫描位置：各个固定磁盘、系统盘优先，再加上当前用户的文件夹。磁盘在一次运行期间不会变，所以只探测一次。</summary>
    private static readonly Lazy<(IReadOnlyList<SpaceRoot> Roots, SpaceRoot? Default)> RootDiscovery = new(DiscoverRoots);

    private static (IReadOnlyList<SpaceRoot> Roots, SpaceRoot? Default) DiscoverRoots()
    {
        var roots = new List<SpaceRoot>();
        var systemDrive = (SpaceRoot?)null;
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                {
                    continue;
                }

                var root = new SpaceRoot(drive.Name, drive.VolumeLabel.Length > 0 ? $"{drive.VolumeLabel}（{drive.Name.TrimEnd('\\')}）" : $"本地磁盘（{drive.Name.TrimEnd('\\')}）");
                roots.Add(root);
                systemDrive ??= string.Equals(drive.Name, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase) ? root : systemDrive;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 列不出磁盘时下面还有“选择文件夹”可用。
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0)
        {
            roots.Add(new SpaceRoot(profile, "我的用户文件夹"));
        }

        return (roots, systemDrive ?? roots.FirstOrDefault());
    }

    partial void OnSelectedNodeChanged(SpaceNode? value)
    {
        RebuildBreadcrumb();
        RebuildDetails();
        RemoveSelectedCommand.NotifyCanExecuteChanged();
    }

    partial void OnHoveredNodeChanged(SpaceNode? value)
    {
        HoverText = value is null || LensRoot is null || LensRoot.Bytes == 0
            ? string.Empty
            : $"{value.Name} · {value.SizeText} · 占 {value.Bytes / (double)LensRoot.Bytes:P1}";
    }

    protected override async Task ScanAsync(CancellationToken ct)
    {
        if (SelectedRoot is not { } chosen)
        {
            ReportError("请先选择一个磁盘或文件夹。");
            return;
        }

        var progress = new Progress<SpaceLensProgress>(p =>
            StatusText = $"正在统计 {chosen.DisplayName}… 已扫描 {p.DirectoriesScanned:N0} 个文件夹，{p.FilesScanned:N0} 个文件");

        try
        {
            var root = await service.ScanAsync(chosen.Path, progress, ct).ConfigureAwait(true);
            LensRoot = root;
            SelectedNode = root;
            HasResults = true;
            IdleSubtitle = root.SizeText;
            StatusKind = "info";
            StatusText = $"{chosen.DisplayName} 共占用 {root.SizeText}（{root.FileCount:N0} 个文件）。点击扇形可以放大看下一层。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportError("无法读取这个位置，请换一个磁盘或文件夹。");
        }
    }

    protected override Task CleanAsync(CancellationToken ct) => Task.CompletedTask;

    [RelayCommand]
    private void NavigateTo(SpaceNode? node)
    {
        if (node is not null && node.CanDrillDown && !node.IsAggregate)
        {
            SelectedNode = node;
        }
    }

    [RelayCommand]
    private void GoUp()
    {
        if (Breadcrumb.Count > 1)
        {
            SelectedNode = Breadcrumb[^2];
        }
    }

    [RelayCommand]
    private async Task BrowseRootAsync()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择要查看的文件夹" };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var folderName = dialog.FolderName.TrimEnd('\\');
        var root = Roots.FirstOrDefault(candidate => string.Equals(candidate.Path.TrimEnd('\\'), folderName, StringComparison.OrdinalIgnoreCase))
            ?? new SpaceRoot(dialog.FolderName, dialog.FolderName);
        if (!Roots.Contains(root))
        {
            Roots.Add(root);
        }

        SelectedRoot = root;
        await RescanCommand.ExecuteAsync(null).ConfigureAwait(true);
    }

    private bool CanRemoveSelected() => SelectedNode is { } node && CanRemove(node);

    // 只允许删除扫描范围内部、而且不在系统关键位置里的东西。
    private bool CanRemove(SpaceNode node)
    {
        if (node.IsAggregate || LensRoot is null)
        {
            return false;
        }

        if (string.Equals(
                System.IO.Path.TrimEndingDirectorySeparator(node.Path),
                System.IO.Path.TrimEndingDirectorySeparator(LensRoot.Path),
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // 系统关键目录本身，以及它们里面的任何东西，都不允许删除。
        foreach (var protectedRoot in ProtectedPaths.GetProtectedRoots(ScanContext.ForCurrentProcess()))
        {
            if (Contains(protectedRoot, node.Path) || Contains(node.Path, protectedRoot))
            {
                return false;
            }
        }

        // 用户的应用数据目录里是各个程序的配置，同样不在这里删。
        foreach (var appData in new[] { Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) })
        {
            if (appData.Length > 0 && (Contains(appData, node.Path) || Contains(node.Path, appData)))
            {
                return false;
            }
        }

        return Contains(LensRoot.Path, node.Path);
    }

    // child 是否等于 parent 或位于 parent 之内。parent 可以是盘符根目录。
    private static bool Contains(string parent, string child)
    {
        var parentPath = System.IO.Path.TrimEndingDirectorySeparator(parent);
        var childPath = System.IO.Path.TrimEndingDirectorySeparator(child);
        if (string.Equals(parentPath, childPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = parentPath.EndsWith(System.IO.Path.DirectorySeparatorChar) ? parentPath : parentPath + System.IO.Path.DirectorySeparatorChar;
        return childPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand(CanExecute = nameof(CanRemoveSelected))]
    private async Task RemoveSelectedAsync()
    {
        if (SelectedNode is not { } node)
        {
            return;
        }

        var kind = node.IsDirectory ? "文件夹" : "文件";
        var message = $"将把这个{kind}“{node.Name}”（{node.SizeText}）移入回收站。\n\n{node.Path}\n\n超过回收站容量上限的内容会被系统直接删除，无法恢复。";
        if (!Confirm(message, "确认删除"))
        {
            return;
        }

        var previousPath = node.Path;
        if (!service.TrySendToRecycleBin(previousPath, node.IsDirectory, out var error))
        {
            ReportError(error ?? "无法删除，可能正在被使用。");
            return;
        }

        ReportSuccess($"已把“{node.Name}”移入回收站，正在重新统计…");
        try
        {
            await ScanAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // 重新统计后回到原来位置的上一级：被删的东西本身已经不在了。
        var parentPath = System.IO.Path.GetDirectoryName(previousPath);
        if (FindByPath(LensRoot, parentPath) is { } located)
        {
            SelectedNode = located;
        }
    }

    private static SpaceNode? FindByPath(SpaceNode? node, string? path)
    {
        if (node is null || string.IsNullOrEmpty(path) || !node.CanDrillDown)
        {
            return null;
        }

        foreach (var child in node.Children)
        {
            if (!child.IsDirectory || child.IsAggregate)
            {
                continue;
            }

            if (string.Equals(System.IO.Path.TrimEndingDirectorySeparator(child.Path), System.IO.Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase))
            {
                return child;
            }

            if (FindByPath(child, path) is { } deeper)
            {
                return deeper;
            }
        }

        return null;
    }

    private void RebuildBreadcrumb()
    {
        Breadcrumb.Clear();
        if (LensRoot is null || SelectedNode is null)
        {
            return;
        }

        var current = LensRoot;
        Breadcrumb.Add(current);
        while (!string.Equals(
                    System.IO.Path.TrimEndingDirectorySeparator(current.Path),
                    System.IO.Path.TrimEndingDirectorySeparator(SelectedNode.Path),
                    StringComparison.OrdinalIgnoreCase)
               && current.CanDrillDown)
        {
            var next = current.Children.FirstOrDefault(child => child.IsDirectory && Contains(child.Path, SelectedNode.Path));
            if (next is null)
            {
                break;
            }

            Breadcrumb.Add(next);
            current = next;
        }
    }

    private void RebuildDetails()
    {
        Details.Clear();
        if (SelectedNode?.Children is { Count: > 0 } children)
        {
            foreach (var child in children.OrderByDescending(item => item.Bytes))
            {
                Details.Add(child);
            }
        }
    }
}
