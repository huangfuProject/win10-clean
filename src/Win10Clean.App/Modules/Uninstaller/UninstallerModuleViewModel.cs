using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Win10Clean.App.Services;
using Win10Clean.App.ViewModels;
using Win10Clean.Core.Formatting;

namespace Win10Clean.App.Modules.Uninstaller;

/// <summary>三选一提示框的回答。</summary>
public enum UninstallPrompt
{
    /// <summary>是：现在处理（清除登记或删除残留）。</summary>
    Confirm,

    /// <summary>否：打开目录，我自己删。</summary>
    OpenFolder,

    /// <summary>取消：先留着。</summary>
    Keep,
}

public sealed class InstalledProgramViewModel(InstalledProgram model)
{
    public InstalledProgram Model { get; } = model;

    public string Name => Model.Name;

    public string Publisher => string.IsNullOrWhiteSpace(Model.Publisher) ? "未知发布者" : Model.Publisher!;

    public string Version => Model.Version ?? string.Empty;

    public string SizeText => Model.EstimatedBytes is { } bytes ? ByteSize.Format(bytes) : "大小未知";

    public string InstallDateText => Model.InstallDate is { } date ? date.ToString("yyyy-MM-dd") : string.Empty;

    public string Location => Model.InstallLocation ?? string.Empty;

    public bool CanUninstall => true;
}

/// <summary>“卸载器”模块：列出已安装的程序，选中后卸载，并在卸载后检查残留。</summary>
public sealed partial class UninstallerModuleViewModel(
    IInstalledProgramService service,
    IProgramUninstallService uninstaller) : ModuleViewModelBase(
    title: "卸载器",
    shortDescription: "卸载不用的程序",
    description: "列出这台电脑上已安装的程序，默认按占用空间从大到小排列。卸载时会先关闭程序正在运行的进程，再启动它自带的卸载向导；卸载完成后会检查安装目录和卸载登记里有没有留下东西。",
    glyph: "\uE8F1")
{
    public ObservableCollection<InstalledProgramViewModel> Programs { get; } = [];

    private ICollectionView? _programsView;

    /// <summary>带筛选的列表视图，延迟到第一次读取时再创建。</summary>
    public ICollectionView ProgramsView => _programsView ??= CreateProgramsView();

    /// <summary>三选一提示框（是 / 否 / 取消），由主窗口接上真实的对话框。</summary>
    public Func<string, string, UninstallPrompt> PromptProvider { get; set; } = (_, _) => UninstallPrompt.Keep;

    private ICollectionView CreateProgramsView()
    {
        var view = CollectionViewSource.GetDefaultView(Programs);
        view.Filter = FilterProgram;
        return view;
    }

    public override object ListContent => this;

    protected override bool HasCleanableSelection => false;

    protected override string SelectedSummary => string.Empty;

    protected override string ScanCaption => "搜索程序";

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UninstallCommand))]
    private InstalledProgramViewModel? _selectedProgram;

    [RelayCommand(CanExecute = nameof(CanUninstall))]
    private Task UninstallAsync() => RunAsync(UninstallCoreAsync);

    private async Task UninstallCoreAsync(CancellationToken ct)
    {
        if (SelectedProgram is not { } item)
        {
            return;
        }

        var program = item.Model;
        var plan = uninstaller.Plan(program);

        var preview = plan.UninstallerExists
            ? "会先关闭它正在运行的进程，再启动它自带的卸载向导。"
            : "它登记的卸载程序已经不在了，通常是之前卸载后留下的登记。";
        if (!Confirm($"即将卸载“{program.Name}”。\n\n{preview}", "确认卸载"))
        {
            return;
        }

        var progress = new Progress<string>(text => StatusText = text);
        var outcome = await uninstaller.UninstallAsync(program, progress, ct).ConfigureAwait(true);
        ct.ThrowIfCancellationRequested();

        var notes = new List<string>();
        if (outcome.StoppedProcesses.Count > 0)
        {
            notes.Add($"关闭了 {outcome.StoppedProcesses.Count} 个进程");
        }

        if (outcome.BlockedProcesses.Count > 0)
        {
            notes.Add($"{outcome.BlockedProcesses.Count} 个进程无法关闭（可能需要管理员权限）");
        }

        // 卸载程序不存在：问用户要不要把这个壳清掉。
        if (!plan.UninstallerExists)
        {
            if (HandleMissingUninstaller(program, outcome, notes) == UninstallPrompt.Confirm)
            {
                await RemoveRegistrationAsync(program, notes, ct).ConfigureAwait(true);
                DeleteResiduals(outcome.Residuals, notes);
            }

            await FinishAsync(program, outcome, notes, askRegistration: false, ct).ConfigureAwait(true);
            return;
        }

        // 卸载程序在，但没能启动：把原因说清楚，别让用户以为已经卸载了。
        if (!outcome.Started)
        {
            ReportError(outcome.Error ?? "无法启动这个程序的卸载程序。");
            await LoadProgramsAsync(ct, updateStatus: false).ConfigureAwait(true);
            return;
        }

        // 卸载完成了：先处理文件残留，再处理注册表里剩下的登记。
        await HandleResidualsAsync(program, outcome, notes, ct).ConfigureAwait(true);
        await FinishAsync(program, outcome, notes, askRegistration: outcome.RegistrationRemains, ct).ConfigureAwait(true);
    }

    /// <summary>卸载程序已经不在了：问清楚要不要清除登记和残留，返回用户的选择。</summary>
    private UninstallPrompt HandleMissingUninstaller(InstalledProgram program, UninstallOutcome outcome, List<string> notes)
    {
        var message = new System.Text.StringBuilder();
        message.Append("“").Append(program.Name).Append("”登记的卸载程序已经不在了。");
        if (!string.IsNullOrWhiteSpace(program.UninstallString))
        {
            message.Append("\n\n").Append(program.UninstallString);
        }

        AppendResidualSummary(message, outcome);

        message.Append("\n\n是：清除这条登记，并把能删除的残留移入回收站");
        message.Append("\n否：打开残留目录，我自己删");
        message.Append("\n取消：什么都不做");

        var choice = PromptProvider(message.ToString(), "清除残留登记");
        switch (choice)
        {
            case UninstallPrompt.Confirm:
                break;

            case UninstallPrompt.OpenFolder:
                OpenResidualFolder(outcome);
                notes.Add("已打开残留目录");
                break;

            default:
                notes.Add("已取消，没有做任何改动");
                break;
        }

        return choice;
    }

    private async Task HandleResidualsAsync(
        InstalledProgram program,
        UninstallOutcome outcome,
        List<string> notes,
        CancellationToken ct)
    {
        if (outcome.Residuals.Count == 0)
        {
            notes.Add("没有发现残留");
            return;
        }

        var message = new System.Text.StringBuilder();
        message.Append("“").Append(program.Name).Append("”已经卸载完成。");
        AppendResidualSummary(message, outcome);
        message.Append("\n\n是：把残留移入回收站（可以在回收站里恢复）");
        message.Append("\n否：打开目录，我自己删");
        message.Append("\n取消：先留着");

        if (PromptProvider(message.ToString(), "检查残留") != UninstallPrompt.Confirm)
        {
            if (outcome.Residuals.Count > 0)
            {
                notes.Add($"保留了 {ByteSize.Format(outcome.Residuals.Sum(item => item.Bytes))} 的残留");
            }

            return;
        }

        DeleteResiduals(outcome.Residuals, notes);
    }

    private void DeleteResiduals(IReadOnlyList<ResidualItem> residuals, List<string> notes)
    {
        if (residuals.Count == 0)
        {
            return;
        }

        var (deleted, failed) = uninstaller.Delete(residuals);
        if (deleted.Count > 0)
        {
            notes.Add($"已把 {ByteSize.Format(residuals.Where(item => deleted.Contains(item.Path)).Sum(item => item.Bytes))} 的残留移入回收站");
        }

        if (failed.Count > 0)
        {
            notes.Add($"{failed.Count} 个残留删不掉（可能没有权限），已打开目录");
            AppRuntime.OpenLocation(Path.GetDirectoryName(failed[0]) is { } parent && Directory.Exists(parent) ? parent : failed[0]);
        }
    }

    private async Task FinishAsync(
        InstalledProgram program,
        UninstallOutcome outcome,
        List<string> notes,
        bool askRegistration,
        CancellationToken ct)
    {
        if (askRegistration &&
            Confirm($"“{program.Name}”的卸载登记还在注册表里，“设置 → 应用”里仍会看到它。\n\n要把它一起删掉吗？", "清除卸载登记"))
        {
            await RemoveRegistrationAsync(program, notes, ct).ConfigureAwait(true);
        }

        await LoadProgramsAsync(ct, updateStatus: false).ConfigureAwait(true);

        if (notes.Count == 0)
        {
            ReportSuccess(outcome.Started ? $"“{program.Name}”已卸载。" : $"“{program.Name}”的卸载程序不存在，已检查过残留。");
            return;
        }

        StatusText = $"“{program.Name}”：" + string.Join("；", notes) + "。";
        StatusKind = notes.Any(note => note.Contains("无法关闭", StringComparison.Ordinal) || note.Contains("删不掉", StringComparison.Ordinal))
            ? "error"
            : "success";
    }

    private async Task RemoveRegistrationAsync(InstalledProgram program, List<string> notes, CancellationToken ct)
    {
        var (removed, error) = await service.RemoveRegistrationAsync(program, ct).ConfigureAwait(true);
        notes.Add(removed ? "卸载登记已清除" : error ?? "卸载登记没有清除");
    }

    private static void AppendResidualSummary(System.Text.StringBuilder message, UninstallOutcome outcome)
    {
        if (outcome.Residuals.Count > 0)
        {
            var total = outcome.Residuals.Sum(item => item.Bytes);
            message.Append("\n\n安装目录里还留有约 ").Append(ByteSize.Format(total)).Append(" 的疑似残留：");
            foreach (var residual in outcome.Residuals.Take(4))
            {
                message.Append("\n· ").Append(residual.Path).Append('（').Append(residual.SizeText).Append('）');
            }

            if (outcome.Residuals.Count > 4)
            {
                message.Append("\n· 还有 ").Append(outcome.Residuals.Count - 4).Append(" 个位置");
            }
        }
        else if (outcome.Started)
        {
            message.Append("\n\n安装目录已经清理干净了。");
        }

        if (outcome.UserDataPaths.Count > 0)
        {
            message.Append("\n\n另外这些位置可能是它的设置和存档（不会自动删除）：");
            foreach (var path in outcome.UserDataPaths.Take(3))
            {
                message.Append("\n· ").Append(path);
            }
        }
    }

    private static void OpenResidualFolder(UninstallOutcome outcome)
    {
        if (outcome.Residuals.Count > 0)
        {
            AppRuntime.OpenLocation(outcome.Residuals[0].Path);
            return;
        }

        if (outcome.UserDataPaths.Count > 0)
        {
            AppRuntime.OpenLocation(outcome.UserDataPaths[0]);
        }
    }

    protected override void OnBusyChanged(bool isBusy) => UninstallCommand.NotifyCanExecuteChanged();

    protected override Task ScanAsync(CancellationToken ct) => LoadProgramsAsync(ct, updateStatus: true);

    private async Task LoadProgramsAsync(CancellationToken ct, bool updateStatus)
    {
        if (updateStatus)
        {
            StatusText = "正在读取已安装的程序…";
        }

        var programs = await Task.Run(() => service.Scan(), ct).ConfigureAwait(true);

        Programs.Clear();
        var ordered = programs
            .OrderByDescending(program => program.EstimatedBytes ?? 0)
            .ThenBy(program => program.Name, StringComparer.CurrentCultureIgnoreCase);
        foreach (var program in ordered)
        {
            Programs.Add(new InstalledProgramViewModel(program));
        }

        var knownBytes = programs.Sum(program => program.EstimatedBytes ?? 0);
        HasResults = true;
        IdleSubtitle = $"{programs.Count} 个程序";
        if (!updateStatus)
        {
            return;
        }

        StatusKind = "info";
        StatusText = programs.Count == 0
            ? "没有读取到已安装的程序。"
            : $"共 {programs.Count} 个程序" + (knownBytes > 0 ? $"，登记的占用约 {FormatBytes(knownBytes)}。" : "。") + "选中一个程序后可以卸载它。";
    }

    // 这个模块没有“清理”动作，大按钮只负责搜索。
    protected override Task CleanAsync(CancellationToken ct) => Task.CompletedTask;

    partial void OnSearchTextChanged(string value) => ProgramsView.Refresh();

    private bool CanUninstall() => SelectedProgram is not null && !IsBusy;

    private bool FilterProgram(object item)
    {
        if (item is not InstalledProgramViewModel program || string.IsNullOrWhiteSpace(SearchText))
        {
            return true;
        }

        var query = SearchText.Trim();
        return program.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
               || program.Publisher.Contains(query, StringComparison.CurrentCultureIgnoreCase);
    }
}
