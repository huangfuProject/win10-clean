using System.Collections.ObjectModel;
using System.ComponentModel;
using Win10Clean.App.Modules.Trash;
using Win10Clean.App.ViewModels;

namespace Win10Clean.App.Modules.Trash;

/// <summary>“回收站”模块：每个磁盘一个条目，勾选后清空。</summary>
public sealed class TrashModuleViewModel(IRecycleBinService recycleBin, Func<IntPtr> ownerWindowProvider) : ModuleViewModelBase(
    title: "回收站",
    shortDescription: "各磁盘回收站的占用",
    description: "查看每个磁盘的回收站占了多少空间，并一键清空。清空之后里面的文件无法再恢复。",
    glyph: "\uEDA2")
{
    public ObservableCollection<SelectableItemViewModel> Bins { get; } = [];

    private SelectableList? _listContent;

    /// <summary>列表包装引用 Bins，延迟到第一次读取时再创建。</summary>
    public override object ListContent => _listContent ??= new SelectableList(Bins);

    protected override bool HasCleanableSelection => Bins.Any(bin => bin.IsSelected && bin.Bytes > 0);

    protected override string SelectedSummary => FormatBytes(Bins.Where(bin => bin.IsSelected).Sum(bin => bin.Bytes));

    protected override string ScanCaption => "查看回收站";

    protected override string CleanVerb => "清空";

    protected override bool IsCleanDestructive => true;

    protected override async Task ScanAsync(CancellationToken ct)
    {
        var bins = await Task.Run(() => recycleBin.Query(), ct).ConfigureAwait(true);

        Bins.Clear();
        foreach (var bin in bins.OrderByDescending(item => item.Bytes))
        {
            var item = new SelectableItemViewModel
            {
                Key = bin.Drive,
                Title = $"回收站（{bin.Drive.TrimEnd('\\')}）",
                Subtitle = $"{bin.Items:N0} 个项目",
                Glyph = "\uEDA2",
                Bytes = bin.Bytes,
                IsSelected = true,
            };
            item.PropertyChanged += OnItemChanged;
            Bins.Add(item);
        }

        var total = bins.Sum(item => item.Bytes);
        HasResults = true;
        IdleSubtitle = total > 0 ? FormatBytes(total) : "回收站是空的";
        StatusKind = "info";
        StatusText = total == 0
            ? "所有磁盘的回收站都是空的。"
            : $"回收站共占用 {FormatBytes(total)}，{bins.Sum(item => item.Items):N0} 个项目。";
    }

    protected override async Task CleanAsync(CancellationToken ct)
    {
        var selected = Bins.Where(bin => bin.IsSelected && bin.Bytes > 0).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var size = FormatBytes(selected.Sum(bin => bin.Bytes));
        if (!Confirm($"将清空 {selected.Count} 个磁盘的回收站，共 {size}。\n\n清空之后这些文件无法再恢复。", "确认清空回收站"))
        {
            StatusText = "已取消，没有清空回收站。";
            StatusKind = "info";
            return;
        }

        var owner = ownerWindowProvider();
        var failures = new List<string>();
        foreach (var bin in selected)
        {
            if (!recycleBin.TryEmpty(bin.Key, owner, out var error) && error is not null)
            {
                failures.Add($"{bin.Title}：{error}");
            }
        }

        await ScanAsync(ct).ConfigureAwait(true);

        if (failures.Count > 0)
        {
            ReportError(string.Join(" ", failures));
        }
        else
        {
            ReportSuccess("回收站已清空。");
        }
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SelectableItemViewModel.IsSelected))
        {
            RefreshState();
        }
    }
}
