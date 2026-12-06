using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Win10Clean.Core.Formatting;

namespace Win10Clean.App.ViewModels;

/// <summary>
/// 列表里一个可勾选的条目。系统垃圾的类别、回收站、大文件都用它，
/// 这样列表的样式只需要写一份。
/// </summary>
public sealed partial class SelectableItemViewModel : ObservableObject
{
    public required string Key { get; init; }

    public required string Title { get; init; }

    /// <summary>标题下面的一行说明。</summary>
    public string Subtitle { get; init; } = string.Empty;

    public string Glyph { get; init; } = "\uE8A5";

    public string? OpenPath { get; init; }

    [ObservableProperty]
    private long _bytes;

    [ObservableProperty]
    private bool _isSelected;

    /// <summary>被锁住的条目显示为不可勾选，例如未提权时的系统级类别。</summary>
    [ObservableProperty]
    private bool _isLocked;

    /// <summary>标题旁边的小标签，例如“系统”。</summary>
    [ObservableProperty]
    private string? _tag;

    [ObservableProperty]
    private string? _warning;

    public string BytesText => ByteSize.Format(Bytes);

    partial void OnBytesChanged(long value) => OnPropertyChanged(nameof(BytesText));
}

/// <summary>可勾选条目的集合包装。类型存在只是为了让 XAML 能按类型匹配到列表模板。</summary>
public sealed class SelectableList
{
    public SelectableList(ObservableCollection<SelectableItemViewModel> items) => Items = items;

    public ObservableCollection<SelectableItemViewModel> Items { get; }
}
