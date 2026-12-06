using System.Collections.ObjectModel;
using System.ComponentModel;
using Win10Clean.App.Modules.Junk;
using Win10Clean.App.Services;
using Win10Clean.App.ViewModels;

namespace Win10Clean.App.Modules.Junk;

/// <summary>“系统垃圾”模块：扫描 → 勾选类别 → 清理。</summary>
public sealed class JunkModuleViewModel(IJunkBackend backend, bool isElevated) : ModuleViewModelBase(
    title: "系统垃圾",
    shortDescription: "临时文件、缓存与更新缓存",
    description: "扫描临时文件、Internet 缓存、崩溃转储和更新缓存。扫描只统计大小，不会删除任何东西；清理时文件先移入隔离区，保留期内可以恢复。",
    glyph: "\uE74D")
{
    private const string MachineScope = "machine";

    public ObservableCollection<SelectableItemViewModel> Categories { get; } = [];

    private SelectableList? _listContent;

    /// <summary>列表包装引用 Categories，延迟到第一次读取时再创建。</summary>
    public override object ListContent => _listContent ??= new SelectableList(Categories);

    /// <summary>用户看得懂的当前模式说明，显示在列表上方。</summary>
    public string BackendNote => backend.UsesService
        ? "正在通过后台服务处理，可以清理全机的文件。"
        : "后台服务未运行：只处理当前用户的文件，系统级项目需要以管理员身份运行。";

    protected override bool HasCleanableSelection => Selected.Count > 0;

    protected override string SelectedSummary => FormatBytes(Selected.Sum(item => item.Bytes));

    private List<SelectableItemViewModel> Selected =>
        Categories.Where(item => item.IsSelected && !item.IsLocked && item.Bytes > 0).ToList();

    protected override async Task ScanAsync(CancellationToken ct)
    {
        var progress = new Progress<ScanProgressInfo>(p =>
            StatusText = $"正在扫描… 已检查 {p.Files:N0} 个文件，{FormatBytes(p.Bytes)}");

        var result = await backend.ScanAsync(progress, ct).ConfigureAwait(true);

        Categories.Clear();
        foreach (var category in result.Categories.OrderByDescending(item => item.Bytes))
        {
            var locked = category.Scope == MachineScope && !isElevated;
            var item = new SelectableItemViewModel
            {
                Key = category.CategoryId,
                Title = category.Title,
                Subtitle = category.Files > 0 ? $"{category.Files:N0} 个文件 · {category.Description}" : category.Description,
                Glyph = category.IconGlyph,
                Bytes = category.Bytes,
                IsSelected = category.Files > 0 && !locked,
                IsLocked = locked,
                Tag = category.Scope == MachineScope ? "系统" : null,
                Warning = locked && category.Files > 0 ? "清理这一项需要以管理员身份运行。" : category.Warning,
                OpenPath = category.Roots.FirstOrDefault(),
            };
            item.PropertyChanged += OnItemChanged;
            Categories.Add(item);
        }

        HasResults = true;
        var total = Categories.Where(item => !item.IsLocked).Sum(item => item.Bytes);
        IdleSubtitle = total > 0 ? FormatBytes(total) : "没有发现垃圾";
        StatusKind = "info";
        StatusText = result.TotalBytes == 0
            ? "没有发现可以清理的文件，系统很干净。"
            : $"发现 {FormatBytes(result.TotalBytes)}（{result.TotalFiles:N0} 个文件）。勾选要清理的类别，然后点击“清理”。";
    }

    protected override async Task CleanAsync(CancellationToken ct)
    {
        var selected = Selected;
        if (selected.Count == 0)
        {
            return;
        }

        var size = FormatBytes(selected.Sum(item => item.Bytes));
        if (!Confirm($"将清理 {selected.Count} 个类别，预计释放 {size}。\n\n文件会先移入隔离区，保留期内可以恢复。", "确认清理"))
        {
            StatusText = "已取消，没有清理任何文件。";
            StatusKind = "info";
            return;
        }

        var progress = new Progress<ScanProgressInfo>(p =>
            StatusText = $"正在清理… 已处理 {p.Files:N0} 个文件，{FormatBytes(p.Bytes)}");
        var result = await backend.CleanAsync(selected.Select(item => item.Key).ToList(), progress, ct).ConfigureAwait(true);

        foreach (var report in result.Categories)
        {
            var item = Categories.FirstOrDefault(candidate => candidate.Key == report.CategoryId);
            if (item is null)
            {
                continue;
            }

            item.Bytes = Math.Max(0, item.Bytes - report.CleanedBytes);
            if (item.Bytes == 0)
            {
                item.IsSelected = false;
            }
        }

        var remaining = Categories.Sum(item => item.Bytes);
        IdleSubtitle = remaining > 0 ? FormatBytes(remaining) : "已清理";
        var skipped = result.SkippedLocked > 0 ? $" {result.SkippedLocked:N0} 个正在使用的文件已跳过。" : string.Empty;
        ReportSuccess($"已清理 {FormatBytes(result.CleanedBytes)}（{result.CleanedFiles:N0} 个文件），保存在隔离区。{skipped}");
        RefreshState();
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SelectableItemViewModel.IsSelected))
        {
            RefreshState();
        }
    }
}
