using System.Collections.ObjectModel;
using System.ComponentModel;
using Win10Clean.App.Modules.Junk;
using Win10Clean.App.Modules.Trash;
using Win10Clean.App.ViewModels;

namespace Win10Clean.App.Modules.SmartScan;

/// <summary>“一键扫描”模块：把系统垃圾和回收站合在一次扫描里，确认后一键清理。</summary>
public sealed class SmartScanModuleViewModel(
    IJunkBackend backend,
    IRecycleBinService recycleBin,
    Func<IntPtr> ownerWindowProvider) : ModuleViewModelBase(
        title: "一键扫描",
        shortDescription: "一次检查垃圾文件和回收站",
        description: "一次检查系统垃圾和回收站，列出每一项占了多少空间。扫描只统计大小，不会删除任何东西；确认之后才会清理。",
        glyph: "\uE895")
{
    private const string RecycleBinKey = "recycle-bin";
    private const string MachineScope = "machine";

    public ObservableCollection<SelectableItemViewModel> Items { get; } = [];

    private SelectableList? _listContent;

    /// <summary>列表包装引用 Items，延迟到第一次读取时再创建。</summary>
    public override object ListContent => _listContent ??= new SelectableList(Items);

    protected override bool HasCleanableSelection => Selected.Count > 0;

    protected override string SelectedSummary => FormatBytes(Selected.Sum(item => item.Bytes));

    private List<SelectableItemViewModel> Selected =>
        Items.Where(item => item.IsSelected && !item.IsLocked && item.Bytes > 0).ToList();

    protected override async Task ScanAsync(CancellationToken ct)
    {
        StatusText = "正在扫描系统垃圾和回收站…";
        var progress = new Progress<ScanProgressInfo>(p =>
            StatusText = $"正在扫描… 已检查 {p.Files:N0} 个文件，{FormatBytes(p.Bytes)}");

        var junkTask = backend.ScanAsync(progress, ct);
        var binsTask = Task.Run(() => recycleBin.Query(), ct);
        await Task.WhenAll(junkTask, binsTask).ConfigureAwait(true);

        var junk = junkTask.Result;
        var bins = binsTask.Result;

        Items.Clear();
        var totalBytes = bins.Sum(bin => bin.Bytes);
        var totalFiles = 0L;

        foreach (var category in junk.Categories)
        {
            var locked = category.Scope == MachineScope && !junk.IsElevated;
            if (locked && category.Bytes == 0)
            {
                continue;
            }

            totalBytes += category.Bytes;
            totalFiles += category.Files;
            var item = new SelectableItemViewModel
            {
                Key = category.CategoryId,
                Title = category.Title,
                Subtitle = category.Files > 0 ? $"{category.Files:N0} 个文件 · {category.Description}" : category.Description,
                Glyph = category.IconGlyph,
                Bytes = category.Bytes,
                IsSelected = category.Bytes > 0 && !locked,
                IsLocked = locked,
                Tag = category.Scope == MachineScope ? "系统" : null,
                Warning = locked && category.Bytes > 0 ? "清理这一项需要以管理员身份运行。" : category.Warning,
                OpenPath = category.Roots.FirstOrDefault(),
            };
            item.PropertyChanged += OnItemChanged;
            Items.Add(item);
        }

        if (bins.Count > 0)
        {
            var binItem = new SelectableItemViewModel
            {
                Key = RecycleBinKey,
                Title = "回收站",
                Subtitle = $"{bins.Sum(bin => bin.Items):N0} 个项目 · 清空后无法恢复",
                Glyph = "\uEDA2",
                Bytes = bins.Sum(bin => bin.Bytes),
                IsSelected = true,
            };
            binItem.PropertyChanged += OnItemChanged;
            Items.Add(binItem);
        }

        var ordered = Items.OrderByDescending(item => item.Bytes).ToList();
        Items.Clear();
        foreach (var item in ordered)
        {
            Items.Add(item);
        }

        HasResults = true;
        IdleSubtitle = totalBytes > 0 ? FormatBytes(totalBytes) : "系统很干净";
        StatusKind = "info";
        StatusText = totalBytes == 0
            ? "没有发现可以清理的内容，系统很干净。"
            : $"发现 {FormatBytes(totalBytes)} 可以清理，其中垃圾文件 {totalFiles:N0} 个。勾选要清理的项目，然后点击“清理”。";
    }

    protected override async Task CleanAsync(CancellationToken ct)
    {
        var selected = Selected;
        if (selected.Count == 0)
        {
            return;
        }

        var size = FormatBytes(selected.Sum(item => item.Bytes));
        var includesRecycleBin = selected.Any(item => item.Key == RecycleBinKey);
        var warning = includesRecycleBin
            ? "垃圾文件会先移入隔离区；回收站清空后无法恢复。"
            : "垃圾文件会先移入隔离区，保留期内可以恢复。";
        if (!Confirm($"将清理 {selected.Count} 个类别，预计释放 {size}。\n\n{warning}", "确认清理"))
        {
            StatusText = "已取消，没有清理任何东西。";
            StatusKind = "info";
            return;
        }

        var progress = new Progress<ScanProgressInfo>(p =>
            StatusText = $"正在清理… 已处理 {p.Files:N0} 个文件，{FormatBytes(p.Bytes)}");

        var junkKeys = selected.Where(item => item.Key != RecycleBinKey).Select(item => item.Key).ToList();
        if (junkKeys.Count > 0)
        {
            var result = await backend.CleanAsync(junkKeys, progress, ct).ConfigureAwait(true);
            foreach (var report in result.Categories)
            {
                var item = Items.FirstOrDefault(candidate => candidate.Key == report.CategoryId);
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
        }

        if (includesRecycleBin)
        {
            var owner = ownerWindowProvider();
            foreach (var bin in recycleBin.Query())
            {
                recycleBin.TryEmpty(bin.Drive, owner, out _);
            }
        }

        var binItem = Items.FirstOrDefault(item => item.Key == RecycleBinKey);
        if (binItem is not null)
        {
            var remaining = recycleBin.Query().Sum(bin => bin.Bytes);
            binItem.Bytes = remaining;
            binItem.IsSelected = remaining > 0;
        }

        IdleSubtitle = "已清理";
        ReportSuccess($"清理完成。");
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
