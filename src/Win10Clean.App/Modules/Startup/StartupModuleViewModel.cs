using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Win10Clean.App.Services;
using Win10Clean.App.ViewModels;

namespace Win10Clean.App.Modules.Startup;

public sealed partial class StartupEntryViewModel : ObservableObject
{
    private readonly Func<StartupEntryViewModel, bool, Task> _toggleRequested;

    public StartupEntryViewModel(StartupEntry entry, Func<StartupEntryViewModel, bool, Task> toggleRequested)
    {
        _toggleRequested = toggleRequested;
        Model = entry;
        _isEnabled = entry.IsEnabled;
    }

    public StartupEntry Model { get; set; }

    public string Name => Model.Name;

    public string Command => Model.Command;

    public string Location => Model.Location;

    public string? Note => Model.Note;

    public bool IsReadOnly => Model.IsReadOnly;

    private bool _isEnabled;

    /// <summary>开关状态。用户拨动时通知模块去应用；应用失败由模块调用 RevertToggle 拨回去。</summary>
    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (SetProperty(ref _isEnabled, value))
            {
                _ = _toggleRequested(this, value);
            }
        }
    }

    private bool _isApplying;

    /// <summary>正在写入注册表。期间把开关锁住，避免连点产生两个相反的请求。</summary>
    public bool IsApplying
    {
        get => _isApplying;
        set
        {
            if (SetProperty(ref _isApplying, value))
            {
                OnPropertyChanged(nameof(CanToggle));
            }
        }
    }

    public bool CanToggle => !IsReadOnly && !IsApplying;

    /// <summary>应用失败时把开关拨回去，不再次触发请求。</summary>
    public void RevertToggle(bool value) => SetProperty(ref _isEnabled, value, nameof(IsEnabled));

    /// <summary>应用成功后同步新的模型（状态文字跟着变），不重新扫描整张列表。</summary>
    public void Apply(StartupEntry entry)
    {
        Model = entry;
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(Note));
        OnPropertyChanged(nameof(CanToggle));
    }
}

/// <summary>登录项列表的包装，供数据模板匹配。</summary>
public sealed class StartupList
{
    public StartupList(ObservableCollection<StartupEntryViewModel> items) => Items = items;

    public ObservableCollection<StartupEntryViewModel> Items { get; }
}

/// <summary>“登录项”模块：查看开机自启项，随时禁用或恢复。</summary>
public sealed class StartupModuleViewModel(IStartupItemService service) : ModuleViewModelBase(
    title: "登录项",
    shortDescription: "管理开机自启项",
    description: "列出会随 Windows 一起启动的程序。关掉开关只是让它在开机时不再启动，随时可以重新打开；和任务管理器里的开关是同一份设置。",
    glyph: "\uE81C")
{
    public ObservableCollection<StartupEntryViewModel> Entries { get; } = [];

    private StartupList? _listContent;

    /// <summary>列表包装引用 Entries，延迟到第一次读取时再创建。</summary>
    public override object ListContent => _listContent ??= new StartupList(Entries);

    // 这个模块没有“清理”动作，大按钮只负责扫描。
    protected override bool HasCleanableSelection => false;

    protected override string SelectedSummary => string.Empty;

    protected override string ScanCaption => "检查登录项";

    protected override async Task ScanAsync(CancellationToken ct)
    {
        StatusText = "正在读取登录项…";
        var entries = await Task.Run(() => service.Scan(), ct).ConfigureAwait(true);

        Entries.Clear();
        foreach (var entry in entries)
        {
            Entries.Add(new StartupEntryViewModel(entry, OnToggleRequested));
        }

        var enabled = entries.Count(entry => entry.IsEnabled);
        HasResults = true;
        IdleSubtitle = $"{entries.Count} 个登录项";
        StatusKind = "info";
        StatusText = entries.Count == 0
            ? "没有发现登录项。"
            : $"共 {entries.Count} 个登录项，其中 {enabled} 个已启用。关掉开关可以阻止它开机启动。";
    }

    protected override Task CleanAsync(CancellationToken ct) => ScanAsync(ct);

    private Task OnToggleRequested(StartupEntryViewModel item, bool enabled)
    {
        _ = ApplyToggleAsync(item, enabled);
        return Task.CompletedTask;
    }

    private async Task ApplyToggleAsync(StartupEntryViewModel item, bool enabled)
    {
        if (item.IsApplying || item.IsReadOnly)
        {
            item.RevertToggle(!enabled);
            return;
        }

        item.IsApplying = true;
        try
        {
            var result = await service.SetEnabledAsync(item.Model, enabled, CancellationToken.None).ConfigureAwait(true);
            if (result.Applied)
            {
                item.Apply(item.Model with
                {
                    IsEnabled = enabled,
                    Note = enabled ? null : "已关闭。在这里或任务管理器里都能重新打开",
                });
                item.RevertToggle(enabled);
                ReportSuccess(enabled ? $"已启用“{item.Name}”。" : $"已禁用“{item.Name}”，下次开机不会再启动。");
            }
            else
            {
                item.RevertToggle(!enabled);
                ReportError(result.Error ?? "无法更改这一项。");
            }
        }
        catch (Exception ex)
        {
            item.RevertToggle(!enabled);
            ReportError(UserFacing.Describe(ex));
        }
        finally
        {
            item.IsApplying = false;
        }
    }
}
