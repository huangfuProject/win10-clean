using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Win10Clean.App.ViewModels;

namespace Win10Clean.App.Modules.Optimization;

public sealed partial class OptimizationItemViewModel : ObservableObject
{
    private readonly Action<OptimizationItemViewModel, bool> _applyRequested;

    public OptimizationItemViewModel(OptimizationItem item, Action<OptimizationItemViewModel, bool> applyRequested)
    {
        _applyRequested = applyRequested;
        Model = item;
        _isApplied = item.IsApplied;
    }

    public OptimizationItem Model { get; set; }

    public string Title => Model.Title;

    public string Description => Model.Description;

    public string Category => Model.Category;

    public string Effect => Model.Effect;

    public string? Note => Model.Note;

    public bool IsReadOnly => Model.IsReadOnly;

    /// <summary>还没有优化、而且有权限优化的项目。</summary>
    public bool IsPending => !Model.IsApplied && !Model.IsReadOnly;

    private bool _isApplied;

    /// <summary>开关状态。用户拨动时通知模块去应用；应用失败由模块调用 RevertToggle 拨回去。</summary>
    public bool IsApplied
    {
        get => _isApplied;
        set
        {
            if (SetProperty(ref _isApplied, value))
            {
                OnIsAppliedChanged(value);
            }
        }
    }

    private void OnIsAppliedChanged(bool value) => _applyRequested(this, value);

    public void RevertToggle(bool value) => SetProperty(ref _isApplied, value, nameof(IsApplied));
}

/// <summary>优化项列表的包装，供数据模板匹配。</summary>
public sealed class OptimizationList
{
    public OptimizationList(ObservableCollection<OptimizationItemViewModel> items, OptimizationModuleViewModel owner)
    {
        Items = items;
        Owner = owner;
    }

    public ObservableCollection<OptimizationItemViewModel> Items { get; }

    public OptimizationModuleViewModel Owner { get; }
}

/// <summary>“系统优化”模块：列出可逆的系统优化项，可以逐个切换，也可以一键全部应用。</summary>
public sealed partial class OptimizationModuleViewModel(IOptimizationService service) : ModuleViewModelBase(
    title: "系统优化",
    shortDescription: "可逆的系统设置开关",
    description: "列出常见的 Windows 10 / 11 优化项，分成性能、隐私、实用三类。每一项都是双向开关，随时可以改回去；标记为“需要管理员”的项目要以管理员身份运行才能更改。",
    glyph: "\uE945")
{
    public ObservableCollection<OptimizationItemViewModel> Items { get; } = [];

    private OptimizationList? _listContent;

    /// <summary>列表包装需要引用本对象，所以延迟到第一次读取时再创建。</summary>
    public override object ListContent => _listContent ??= new OptimizationList(Items, this);

    protected override bool HasCleanableSelection => Items.Any(item => item.IsPending);

    protected override string SelectedSummary => $"{Items.Count(item => item.IsPending)} 项";

    protected override string ScanCaption => "检查可优化项";

    protected override string CleanVerb => "一键优化";

    [ObservableProperty]
    private bool _needsExplorerRestart;

    protected override async Task ScanAsync(CancellationToken ct)
    {
        StatusText = "正在检查系统设置…";
        var items = await Task.Run(() => service.Scan(), ct).ConfigureAwait(true);

        Items.Clear();
        var ordered = items.ToList();
        ordered.Sort(Compare);
        foreach (var item in ordered)
        {
            Items.Add(new OptimizationItemViewModel(item, OnApplyRequested));
        }

        var pending = Items.Count(item => item.IsPending);
        HasResults = true;
        IdleSubtitle = $"{pending} 项可优化";
        StatusKind = "info";
        StatusText = pending == 0
            ? "所有优化项都已应用。"
            : $"发现 {pending} 项可以优化。可以逐个打开开关，也可以点击“一键优化”全部应用。";
    }

    protected override async Task CleanAsync(CancellationToken ct)
    {
        var pending = Items.Where(item => item.IsPending).ToList();
        if (pending.Count == 0)
        {
            return;
        }

        if (!Confirm($"将应用 {pending.Count} 项系统优化。\n\n所有项目之后都可以在列表里单独改回去。", "确认优化"))
        {
            StatusText = "已取消，没有更改任何设置。";
            StatusKind = "info";
            return;
        }

        var applied = 0;
        var failed = 0;
        for (var index = 0; index < pending.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            StatusText = $"正在应用… {index + 1}/{pending.Count}：{pending[index].Title}";
            pending[index].IsApplied = true;
            if (pending[index].Model.IsApplied)
            {
                applied++;
            }
            else
            {
                failed++;
            }

            await Task.Delay(30, ct).ConfigureAwait(true);
        }

        if (failed > 0)
        {
            ReportError($"已应用 {applied} 项，{failed} 项应用失败。");
        }
        else
        {
            ReportSuccess($"已应用 {applied} 项优化。" + (NeedsExplorerRestart ? " 部分设置要重启资源管理器后才生效。" : string.Empty));
        }

        RefreshState();
    }

    private void OnApplyRequested(OptimizationItemViewModel item, bool applied)
    {
        if (service.TrySetApplied(item.Model.Id, applied, out var error))
        {
            item.Model = item.Model with { IsApplied = applied };
            if (applied && item.Effect == "重启资源管理器后生效")
            {
                NeedsExplorerRestart = true;
            }

            ReportSuccess(applied ? $"已应用“{item.Title}”。{item.Effect}。" : $"已还原“{item.Title}”。");
        }
        else
        {
            item.RevertToggle(!applied);
            ReportError(error ?? "无法更改这一项。");
        }

        RefreshState();
    }

    [RelayCommand]
    private async Task RestartExplorerAsync()
    {
        if (!Confirm("重启资源管理器会关闭所有已经打开的文件夹窗口。要继续吗？", "重启资源管理器"))
        {
            return;
        }

        foreach (var process in Process.GetProcessesByName("explorer"))
        {
            using (process)
            {
                try
                {
                    process.Kill();
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    // 结束不了的进程跳过。
                }
            }
        }

        // 资源管理器被结束后系统常常会自动重新启动，稍等一下再判断要不要手动启动。
        await Task.Delay(1500).ConfigureAwait(true);
        if (Process.GetProcessesByName("explorer").Length == 0)
        {
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "explorer.exe")) { UseShellExecute = true });
        }

        NeedsExplorerRestart = false;
        ReportSuccess("资源管理器已重启。");
    }

    private static int Compare(OptimizationItem left, OptimizationItem right)
    {
        var byCategory = string.CompareOrdinal(left.Category, right.Category);
        return byCategory != 0 ? byCategory : string.Compare(left.Title, right.Title, StringComparison.CurrentCultureIgnoreCase);
    }
}
