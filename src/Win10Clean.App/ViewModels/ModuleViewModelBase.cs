using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Win10Clean.App.Services;
using Win10Clean.Core.Formatting;

namespace Win10Clean.App.ViewModels;

/// <summary>
/// 所有模块页面的公共部分：顶部大按钮的状态、主操作、取消、状态文字。
/// 子类只需要实现“扫描”和“清理”两件事，其余的状态切换都在这里完成。
/// </summary>
public abstract partial class ModuleViewModelBase : ObservableObject
{
    private CancellationTokenSource? _cts;

    protected ModuleViewModelBase(string title, string shortDescription, string description, string glyph)
    {
        Title = title;
        ShortDescription = shortDescription;
        Description = description;
        Glyph = glyph;

        OpenLocationCommand = new RelayCommand<string?>(AppRuntime.OpenLocation, path => !string.IsNullOrEmpty(path));
        PrimaryCommand = new AsyncRelayCommand(PrimaryCoreAsync, () => !IsBusy && (HasCleanableSelection || CanScan));
        RescanCommand = new AsyncRelayCommand(RescanCoreAsync, () => !IsBusy && CanScan);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
    }

    public string Title { get; }

    public string ShortDescription { get; }

    public string Description { get; }

    public string Glyph { get; }

    /// <summary>页面上半部分大按钮上的主标题。</summary>
    public IAsyncRelayCommand PrimaryCommand { get; }

    /// <summary>无论当前处于什么状态，都重新扫描一次。</summary>
    public IAsyncRelayCommand RescanCommand { get; }

    public IRelayCommand CancelCommand { get; }

    /// <summary>“在资源管理器中打开”，供列表项使用。</summary>
    public IRelayCommand<string?> OpenLocationCommand { get; }

    /// <summary>需要用户确认时调用的对话框，参数是说明和标题。由主窗口接上真实的对话框。</summary>
    public Func<string, string, bool> ConfirmProvider { get; set; } = (_, _) => true;

    /// <summary>
    /// 弹出确认框。等待用户回答期间不算“处理中”：界面照常显示可清理的数量，也不出现“取消”，
    /// 用户答“否”之后看起来就像什么都没发生。
    /// </summary>
    protected bool Confirm(string message, string title)
    {
        IsBusy = false;
        ShowProgressBar = false;
        var statusWhileAsking = StatusText;
        StatusText = string.Empty;
        try
        {
            return ConfirmProvider(message, title);
        }
        finally
        {
            // 用户答“是”时操作随即开始，恢复忙碌状态；操作已经结束则保持空闲。
            if (_cts is not null)
            {
                IsBusy = true;
                ShowProgressBar = true;
                StatusText = statusWhileAsking;
            }
        }
    }

    /// <summary>列表区域显示什么。每种模块给出自己的列表对象，由对应的数据模板渲染。</summary>
    public abstract object ListContent { get; }

    [ObservableProperty]
    private string _orbTitle = "扫描";

    [ObservableProperty]
    private string _orbSubtitle = "点击开始";

    /// <summary>NaN 表示不显示进度环；0 到 1 是确定的进度；负数表示不确定进度的转圈。</summary>
    [ObservableProperty]
    private double _orbProgress = double.NaN;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _primaryCaption = "扫描";

    [ObservableProperty]
    private bool _primaryIsDanger;

    [ObservableProperty]
    private string _statusText = string.Empty;

    /// <summary>info、success 或 error，决定状态文字的颜色。</summary>
    [ObservableProperty]
    private string _statusKind = "info";

    [ObservableProperty]
    private bool _showProgressBar;

    [ObservableProperty]
    private bool _hasResults;

    /// <summary>没有结果时大按钮上的副标题。子类在扫描结束后可以改成上一次的结果。</summary>
    protected string IdleSubtitle { get; set; } = "点击开始扫描";

    protected virtual string ScanCaption => "扫描";

    protected virtual string CleanVerb => "清理";

    /// <summary>清理动作是否不可恢复（例如清空回收站），决定按钮是否使用警示色。</summary>
    protected virtual bool IsCleanDestructive => false;

    protected virtual bool CanScan => true;

    protected abstract Task ScanAsync(CancellationToken ct);

    protected abstract Task CleanAsync(CancellationToken ct);

    protected abstract bool HasCleanableSelection { get; }

    /// <summary>当前选中的内容有多少，例如“1.2 GB”或“3 项”。</summary>
    protected abstract string SelectedSummary { get; }

    /// <summary>子类的状态变了（比如勾选变化）之后调用，刷新按钮文字和可用状态。</summary>
    protected void RefreshState()
    {
        var hasSelection = HasCleanableSelection;
        OrbTitle = IsBusy ? "处理中" : hasSelection ? CleanVerb : ScanCaption;
        OrbSubtitle = IsBusy ? "请稍候" : hasSelection ? SelectedSummary : IdleSubtitle;
        PrimaryCaption = IsBusy ? "处理中…" : hasSelection ? $"{CleanVerb} {SelectedSummary}" : ScanCaption;
        PrimaryIsDanger = hasSelection && IsCleanDestructive;
        PrimaryCommand.NotifyCanExecuteChanged();
        RescanCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// 对象构造完成之后由组装方调用一次，让按钮和标题显示子类自己的文案。
    /// 子类都用主构造函数，没有地方写初始化语句，所以这一步放在外面。
    /// </summary>
    public void InitializeState() => RefreshState();

    /// <summary>子类在执行完一个独立动作（比如卸载某个程序）之后，重新扫描并刷新界面。</summary>
    protected Task RunAndScanAsync(Func<CancellationToken, Task> operation) => ExecuteAsync(async ct =>
    {
        await operation(ct).ConfigureAwait(true);
        await ScanAsync(ct).ConfigureAwait(true);
    });

    /// <summary>只执行一个动作，不自动重新扫描（需要时由子类自己刷新列表，状态文字才不会被覆盖）。</summary>
    protected Task RunAsync(Func<CancellationToken, Task> operation) => ExecuteAsync(operation);

    protected void ReportSuccess(string text)
    {
        StatusText = text;
        StatusKind = "success";
    }

    protected void ReportError(string text)
    {
        StatusText = text;
        StatusKind = "error";
    }

    private Task PrimaryCoreAsync() => ExecuteAsync(HasCleanableSelection ? CleanAsync : ScanAsync);

    private Task RescanCoreAsync() => ExecuteAsync(ScanAsync);

    private async Task ExecuteAsync(Func<CancellationToken, Task> operation)
    {
        if (IsBusy)
        {
            return;
        }

        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        ShowProgressBar = true;
        OrbProgress = -1;
        StatusKind = "info";
        StatusText = "正在处理…";

        try
        {
            await operation(cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            ReportSuccess("已取消。");
        }
        catch (Exception ex)
        {
            ReportError(UserFacing.Describe(ex));
        }
        finally
        {
            _cts = null;
            IsBusy = false;
            ShowProgressBar = false;
            OrbProgress = double.NaN;
            RefreshState();
        }
    }

    partial void OnIsBusyChanged(bool value)
    {
        RefreshState();
        OnBusyChanged(value);
    }

    /// <summary>忙闲状态变化时通知子类，让它们刷新自己额外的命令。</summary>
    protected virtual void OnBusyChanged(bool isBusy)
    {
    }

    protected static string FormatBytes(long bytes) => ByteSize.Format(bytes);
}
