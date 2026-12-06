using System.Windows;
using System.Windows.Interop;

namespace Win10Clean.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    /// <summary>本窗口的原生句柄，供需要父窗口的系统对话框使用（例如清空回收站）。</summary>
    public IntPtr ResolveOwnerHandle() => new WindowInteropHelper(this).EnsureHandle();
}
