using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Win10Clean.App.ViewModels;

/// <summary>主窗口：左侧模块导航，右侧是当前模块的页面。</summary>
public sealed partial class MainWindowViewModel : ObservableObject
{
    public MainWindowViewModel(IReadOnlyList<ModuleViewModelBase> modules, string serviceStatusText, string serviceStatusKind)
    {
        Modules = modules;
        _currentModule = modules[0];
        _serviceStatusText = serviceStatusText;
        _serviceStatusKind = serviceStatusKind;
    }

    public IReadOnlyList<ModuleViewModelBase> Modules { get; }

    [ObservableProperty]
    private ModuleViewModelBase? _currentModule;

    [ObservableProperty]
    private string _serviceStatusText;

    /// <summary>info、success 或 warning，决定状态指示点的颜色。</summary>
    [ObservableProperty]
    private string _serviceStatusKind;
}
