using System.Collections.ObjectModel;
using System.ComponentModel;
using Win10Clean.App.ViewModels;

namespace Win10Clean.App.Modules.LargeFiles;

/// <summary>“大型与旧文件”模块：找出占空间的文件，由用户逐项确认后移入回收站。</summary>
public sealed class LargeFilesModuleViewModel(ILargeFileService service) : ModuleViewModelBase(
    title: "大型与旧文件",
    shortDescription: "找出又大又久没用的文件",
    description: "在桌面、文档、下载、视频、图片、音乐这些文件夹里，找出超过 100 MB 且 180 天没有修改过的文件，以及所有超过 1 GB 的文件。默认都不勾选，请逐项确认。",
    glyph: "\uE8B7")
{
    public ObservableCollection<SelectableItemViewModel> Files { get; } = [];

    private SelectableList? _listContent;

    /// <summary>列表包装引用 Files，延迟到第一次读取时再创建。</summary>
    public override object ListContent => _listContent ??= new SelectableList(Files);

    protected override bool HasCleanableSelection => Files.Any(file => file.IsSelected && file.Bytes > 0);

    protected override string SelectedSummary => FormatBytes(Files.Where(file => file.IsSelected).Sum(file => file.Bytes));

    protected override string ScanCaption => "查找";

    protected override string CleanVerb => "移到回收站";

    protected override async Task ScanAsync(CancellationToken ct)
    {
        var progress = new Progress<LargeFileScanProgress>(p =>
            StatusText = $"正在查找… 已检查 {p.FilesScanned:N0} 个文件，{FormatBytes(p.BytesScanned)}");

        var files = await service.ScanAsync(progress, ct).ConfigureAwait(true);

        Files.Clear();
        foreach (var file in files)
        {
            var item = new SelectableItemViewModel
            {
                Key = file.Path,
                Title = file.Name,
                Subtitle = $"{file.Folder} · 最后修改 {file.LastWriteUtc.ToLocalTime():yyyy-MM-dd}",
                Glyph = "\uE8A5",
                Bytes = file.Bytes,
                IsSelected = false,
                OpenPath = file.Path,
            };
            item.PropertyChanged += OnItemChanged;
            Files.Add(item);
        }

        HasResults = true;
        var total = files.Sum(file => file.Bytes);
        IdleSubtitle = total > 0 ? $"{Files.Count} 个文件 · {FormatBytes(total)}" : "没有发现";
        StatusKind = "info";
        StatusText = files.Count == 0
            ? "没有发现大文件。"
            : $"发现 {files.Count} 个文件，共 {FormatBytes(total)}。只列出 {files.Count} 个最大的结果，请确认后再勾选。";
    }

    protected override async Task CleanAsync(CancellationToken ct)
    {
        var selected = Files.Where(file => file.IsSelected).Select(file => (file.Key, file.Title, file.Bytes)).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var size = FormatBytes(selected.Sum(file => file.Bytes));
        if (!Confirm(
                $"将把 {selected.Count} 个文件（共 {size}）移入回收站。\n\n注意：超过回收站容量上限的超大文件会被系统直接删除，无法恢复。",
                "确认移到回收站"))
        {
            StatusText = "已取消，没有移动任何文件。";
            StatusKind = "info";
            return;
        }

        StatusText = "正在移入回收站…";
        var moved = new List<string>();
        var failures = new List<string>();
        foreach (var file in selected)
        {
            ct.ThrowIfCancellationRequested();
            if (service.TrySendToRecycleBin(file.Key, out var error))
            {
                moved.Add(file.Key);
            }
            else
            {
                failures.Add($"{file.Title}：{error}");
            }
        }

        foreach (var path in moved)
        {
            var item = Files.FirstOrDefault(file => file.Key == path);
            if (item is not null)
            {
                Files.Remove(item);
            }
        }

        await ScanAsync(ct).ConfigureAwait(true);
        if (failures.Count > 0)
        {
            ReportError(string.Join(" ", failures));
        }
        else
        {
            ReportSuccess($"已把 {moved.Count} 个文件移入回收站，共 {size}。");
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
