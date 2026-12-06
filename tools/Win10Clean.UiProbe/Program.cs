using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Forms;

// 界面冒烟测试工具。只做三件事：启动界面程序、按名称点控件、给主窗口截图。
// 每次调用执行一条命令，界面程序在多次调用之间保持运行。
//   UiProbe <输出目录> launch [界面程序路径]
//   UiProbe <输出目录> window
//   UiProbe <输出目录> dump
//   UiProbe <输出目录> shot [名称]
//   UiProbe <输出目录> click <控件名称>
//   UiProbe <输出目录> clicktype <控件类型> <控件名称>
//   UiProbe <输出目录> close
//   UiProbe <输出目录> toggle <某一行的名称>
//   UiProbe <输出目录> clickat <窗口内 X> <窗口内 Y>
//   UiProbe <输出目录> dialogs | dialogclick <按钮名称> | shotdialog [名称]

if (args.Length < 2)
{
    Console.Error.WriteLine("用法：Win10Clean.UiProbe <输出目录> <launch [exe]|window|dump|shot [名称]|click <名称>|clicktype <控件类型> <名称>|close>");
    return 2;
}

Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
var outputDirectory = Path.GetFullPath(args[0]);
Directory.CreateDirectory(outputDirectory);
var command = args[1].ToLowerInvariant();

// 让窗口坐标和截图像素一一对应，不受系统缩放比例影响。
_ = Native.SetProcessDPIAware();

const string AppName = "Win10Clean.App";
const int MaxDepth = 14;
const int MaxChildren = 40;

return command switch
{
    "launch" => Launch(args.Length > 2 && args[2].Length > 0 ? Path.GetFullPath(args[2]) : null),
    "window" => Window(),
    "dump" => Dump(outputDirectory),
    "shot" => Shot(outputDirectory, args.Length > 2 ? args[2] : "shot"),
    "click" => Click(null, args.Length > 2 ? args[2] : string.Empty),
    "clicktype" => Click(args.Length > 3 ? args[2] : null, args.Length > 3 ? args[3] : string.Empty),
    "close" => Close(),
    "toggle" => Toggle(args.Length > 2 ? args[2] : string.Empty),
    "clickat" => ClickAtWindowPoint(outputDirectory, args),
    "moveat" => MoveAt(outputDirectory, args),
    "wheel" => Wheel(outputDirectory, args),
    "settext" => SetText(args),
    "dialogs" => Dialogs(),
    "dialogclick" => DialogClick(args.Length > 2 ? args[2] : string.Empty),
    "shotdialog" => ShotDialog(outputDirectory, args.Length > 2 ? args[2] : "dialog"),
    _ => Unknown(command),
};

static int Unknown(string command)
{
    Console.Error.WriteLine("未知命令：" + command);
    return 2;
}

static Process? FindApp()
{
    var candidates = Process.GetProcessesByName(AppName);
    var app = candidates.OrderByDescending(SafeStartTime).FirstOrDefault();
    foreach (var other in candidates)
    {
        if (!ReferenceEquals(other, app))
        {
            other.Dispose();
        }
    }

    return app;
}

static DateTime SafeStartTime(Process process)
{
    try
    {
        return process.StartTime;
    }
    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
    {
        return DateTime.MinValue;
    }
}

static (Process Process, IntPtr Handle)? GetWindow()
{
    var app = FindApp();
    if (app is null)
    {
        Console.Error.WriteLine("界面程序没有在运行。");
        return null;
    }

    for (var i = 0; i < 40 && app.MainWindowHandle == IntPtr.Zero; i++)
    {
        Thread.Sleep(250);
        app.Refresh();
    }

    var handle = app.MainWindowHandle;
    if (handle == IntPtr.Zero)
    {
        Console.Error.WriteLine("找不到界面程序的主窗口。");
        return null;
    }

    return (app, handle);
}

static void Activate(IntPtr handle)
{
    Native.ShowWindow(handle, Native.ShowWindowRestore);
    if (!Native.SetForegroundWindow(handle))
    {
        // 系统防抢焦点时直接设置会被拒绝，先按一下 Alt 再设置就能成功。
        SendKeys.SendWait("%");
        _ = Native.SetForegroundWindow(handle);
    }

    Thread.Sleep(600);
}

static Rectangle GetRect(IntPtr handle)
{
    _ = Native.GetWindowRect(handle, out var native);
    return Rectangle.FromLTRB(native.Left, native.Top, native.Right, native.Bottom);
}

static int Launch(string? executablePath)
{
    if (FindApp() is not null)
    {
        Console.WriteLine("界面程序已经在运行。");
        return Window();
    }

    if (executablePath is null)
    {
        Console.Error.WriteLine("需要指定界面程序的路径。");
        return 2;
    }

    Process.Start(new ProcessStartInfo(executablePath) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(executablePath)! });
    if (GetWindow() is not { } window)
    {
        return 1;
    }

    Activate(window.Handle);
    return Window();
}

static int Window()
{
    if (GetWindow() is not { } window)
    {
        return 1;
    }

    var rect = GetRect(window.Handle);
    Console.WriteLine($"窗口“{window.Process.MainWindowTitle}”，位置 {rect.X},{rect.Y}，大小 {rect.Width}x{rect.Height}");
    return 0;
}

static int Shot(string outputDirectory, string name)
{
    if (GetWindow() is not { } window)
    {
        return 1;
    }

    Activate(window.Handle);
    var rect = GetRect(window.Handle);
    if (rect.Width <= 0 || rect.Height <= 0)
    {
        Console.Error.WriteLine("窗口大小不正常，没有截图。");
        return 1;
    }

    using var bitmap = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
    Capture(bitmap, rect);
    var path = Path.Combine(outputDirectory, name + ".png");
    bitmap.Save(path, ImageFormat.Png);
    Console.WriteLine("截图：" + path);
    return 0;
}

static void Capture(Bitmap bitmap, Rectangle area)
{
    using var graphics = Graphics.FromImage(bitmap);
    graphics.CopyFromScreen(area.Location, Point.Empty, area.Size, CopyPixelOperation.SourceCopy);
}

// 对话框（确认框）是同一进程的独立窗口，类名固定为 #32770。
static AutomationElement? FindDialog()
{
    if (FindApp() is not { } app)
    {
        return null;
    }

    var condition = new AndCondition(
        new PropertyCondition(AutomationElement.ProcessIdProperty, app.Id),
        new PropertyCondition(AutomationElement.ClassNameProperty, "#32770"));
    var dialog = AutomationElement.RootElement.FindFirst(TreeScope.Children, condition);
    if (dialog is not null || app.MainWindowHandle == IntPtr.Zero)
    {
        return dialog;
    }

    // 被主窗口拥有的对话框在自动化树里挂在主窗口下面，不在桌面根节点下。
    return AutomationElement.FromHandle(app.MainWindowHandle).FindFirst(TreeScope.Descendants, condition);
}

static Rectangle ToRectangle(System.Windows.Rect rect) =>
    Rectangle.FromLTRB((int)rect.Left, (int)rect.Top, (int)rect.Right, (int)rect.Bottom);

static Point Center(System.Windows.Rect rect) =>
    new((int)(rect.Left + rect.Width / 2), (int)(rect.Top + rect.Height / 2));

static int Dialogs()
{
    if (FindDialog() is not { } dialog)
    {
        Console.WriteLine("没有对话框。");
        return 1;
    }

    Console.WriteLine($"对话框“{dialog.Current.Name}”");
    foreach (var element in dialog.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>())
    {
        Console.WriteLine("  " + element.Current.ControlType.ProgrammaticName + " | " + element.Current.Name);
    }

    return 0;
}

static int DialogClick(string name)
{
    if (FindDialog() is not { } dialog)
    {
        Console.Error.WriteLine("没有对话框。");
        return 1;
    }

    var button = dialog.FindFirst(TreeScope.Descendants, new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new PropertyCondition(AutomationElement.NameProperty, name)));
    if (button is null)
    {
        Console.Error.WriteLine("对话框里没有按钮“" + name + "”。");
        return 1;
    }

    if (button.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
    {
        ((InvokePattern)pattern).Invoke();
    }
    else
    {
        ClickAt(Center(button.Current.BoundingRectangle));
    }

    Console.WriteLine($"已点击对话框按钮“{name}”");
    return 0;
}

static int ShotDialog(string outputDirectory, string name)
{
    if (FindDialog() is not { } dialog)
    {
        Console.Error.WriteLine("没有对话框。");
        return 1;
    }

    var area = ToRectangle(dialog.Current.BoundingRectangle);
    using var bitmap = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb);
    Capture(bitmap, area);
    var path = Path.Combine(outputDirectory, name + ".png");
    bitmap.Save(path, ImageFormat.Png);
    Console.WriteLine("截图：" + path);
    return 0;
}

// 切换列表里某一行的勾选：先按文字找到所在行，再操作这一行里的复选框。
static int Toggle(string name)
{
    if (GetWindow() is not { } window)
    {
        return 1;
    }

    var root = AutomationElement.FromHandle(window.Handle);
    var text = root.FindFirst(TreeScope.Descendants, new AndCondition(
        new PropertyCondition(AutomationElement.NameProperty, name),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)));
    if (text is null)
    {
        Console.Error.WriteLine("没有找到“" + name + "”这一行。");
        return 1;
    }

    var walker = TreeWalker.ControlViewWalker;
    var row = text;
    while (row is not null && row.Current.ControlType != ControlType.DataItem && row.Current.ControlType != ControlType.ListItem)
    {
        row = walker.GetParent(row);
    }

    var checkBox = row?.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox));
    if (row is null || checkBox is null)
    {
        Console.Error.WriteLine("“" + name + "”这一行没有复选框。");
        return 1;
    }

    Activate(window.Handle);
    if (checkBox.TryGetCurrentPattern(TogglePattern.Pattern, out var pattern))
    {
        ((TogglePattern)pattern).Toggle();
    }
    else
    {
        ClickAt(Center(checkBox.Current.BoundingRectangle));
    }

    Console.WriteLine($"已切换“{name}”的勾选");
    return 0;
}

// 在窗口内的指定位置点一下，用来验证自绘图表的命中位置（截图上的坐标就是窗口内坐标）。
static int ClickAtWindowPoint(string outputDirectory, string[] args)
{
    _ = outputDirectory;
    if (args.Length < 4 || !int.TryParse(args[2], out var x) || !int.TryParse(args[3], out var y))
    {
        Console.Error.WriteLine("用法：clickat <窗口内 X> <窗口内 Y>");
        return 2;
    }

    if (GetWindow() is not { } window)
    {
        return 1;
    }

    Activate(window.Handle);
    var rect = GetRect(window.Handle);
    ClickAt(new Point(rect.X + x, rect.Y + y));
    Console.WriteLine($"已在窗口内 {x},{y} 处点击（屏幕 {rect.X + x},{rect.Y + y}）");
    return 0;
}

// 在窗口内的指定位置滚动鼠标滚轮（负数向下），用来验证列表确实能滚动。
static int Wheel(string outputDirectory, string[] args)
{
    _ = outputDirectory;
    if (args.Length < 5 ||
        !int.TryParse(args[2], out var x) ||
        !int.TryParse(args[3], out var y) ||
        !int.TryParse(args[4], out var delta))
    {
        Console.Error.WriteLine("用法：wheel <窗口内 X> <窗口内 Y> <滚动量>");
        return 2;
    }

    if (GetWindow() is not { } window)
    {
        return 1;
    }

    Activate(window.Handle);
    var rect = GetRect(window.Handle);
    _ = Native.GetCursorPos(out var previous);
    _ = Native.SetCursorPos(rect.X + x, rect.Y + y);
    Thread.Sleep(120);
    // mouse_event 的滚动量放在 dwData 的高位字里，一位等于一个滚轮刻度（120）。
    Native.MouseEvent(Native.MouseEventWheel, 0, 0, unchecked((uint)(delta << 16)), UIntPtr.Zero);
    Thread.Sleep(400);
    _ = Native.SetCursorPos(previous.X, previous.Y);
    Console.WriteLine($"已在窗口内 {x},{y} 处滚动 {delta}");
    return 0;
}

// 直接给输入框设置文字（例如卸载器的搜索框），用来在长列表里筛出某一行。
static int SetText(string[] args)
{
    if (args.Length < 5)
    {
        Console.Error.WriteLine("用法：settext <控件类型|-> <控件名称|-> <文字>");
        return 2;
    }

    if (GetWindow() is not { } window)
    {
        return 1;
    }

    var root = AutomationElement.FromHandle(window.Handle);
    Condition condition = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
    if (args[2] != "-")
    {
        condition = new AndCondition(
            condition,
            new PropertyCondition(AutomationElement.NameProperty, args[2]));
    }

    var edit = root.FindFirst(TreeScope.Descendants, condition);
    if (edit is null)
    {
        Console.Error.WriteLine("没有找到输入框。");
        return 1;
    }

    Activate(window.Handle);
    if (!edit.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern))
    {
        Console.Error.WriteLine("这个输入框不支持直接设置文字。");
        return 1;
    }

    ((ValuePattern)pattern).SetValue(args[4]);
    Console.WriteLine($"已把输入框设为“{args[4]}”");
    return 0;
}

// 只把鼠标移到窗口内的指定位置（不点），用来验证自绘图表的悬停命中。
static int MoveAt(string outputDirectory, string[] args)
{
    _ = outputDirectory;
    if (args.Length < 4 || !int.TryParse(args[2], out var x) || !int.TryParse(args[3], out var y))
    {
        Console.Error.WriteLine("用法：moveat <窗口内 X> <窗口内 Y>");
        return 2;
    }

    if (GetWindow() is not { } window)
    {
        return 1;
    }

    Activate(window.Handle);
    var rect = GetRect(window.Handle);
    _ = Native.SetCursorPos(rect.X + x, rect.Y + y);
    Thread.Sleep(400);
    Console.WriteLine($"鼠标已停在窗口内 {x},{y}");
    return 0;
}

static int Dump(string outputDirectory){
    if (GetWindow() is not { } window)
    {
        return 1;
    }

    var builder = new StringBuilder();
    Walk(AutomationElement.FromHandle(window.Handle), 0, builder);
    var path = Path.Combine(outputDirectory, "tree.txt");
    File.WriteAllText(path, builder.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    Console.WriteLine("控件树：" + path);
    return 0;
}

static void Walk(AutomationElement element, int depth, StringBuilder builder)
{
    var current = element.Current;
    var text = current.Name.Replace('\n', ' ').Replace('\r', ' ');
    builder.Append(' ', depth * 2)
        .Append(current.ControlType.ProgrammaticName.Replace("ControlType.", string.Empty, StringComparison.Ordinal))
        .Append(" | ").Append(text)
        .Append(" | id=").Append(current.AutomationId)
        .Append(" | ").Append(current.ClassName)
        .AppendLine();

    if (depth >= MaxDepth)
    {
        return;
    }

    // 列表里同类的项很多，每个父节点只展开前若干个，控件树文件才不会大得没法看。
    var walker = TreeWalker.RawViewWalker;
    var child = walker.GetFirstChild(element);
    for (var shown = 0; shown < MaxChildren && child is not null; shown++)
    {
        Walk(child, depth + 1, builder);
        child = walker.GetNextSibling(child);
    }

    if (child is not null)
    {
        builder.Append(' ', (depth + 1) * 2).AppendLine("… 后面的同类项省略");
    }
}

static int Click(string? controlType, string name)
{
    if (GetWindow() is not { } window)
    {
        return 1;
    }

    var root = AutomationElement.FromHandle(window.Handle);
    var typeCondition = MatchControlType(controlType);
    var exact = typeCondition is null
        ? (Condition)new PropertyCondition(AutomationElement.NameProperty, name)
        : new AndCondition(new PropertyCondition(AutomationElement.NameProperty, name), typeCondition);
    var candidates = root.FindAll(TreeScope.Descendants, exact).Cast<AutomationElement>().ToList();

    // 名称对不上时退一步按“包含”匹配，并排除不可见和不可用的控件。
    if (candidates.Count == 0 && controlType is null)
    {
        candidates = root.FindAll(TreeScope.Descendants, Condition.TrueCondition)
            .Cast<AutomationElement>()
            .Where(item => item.Current.Name.Contains(name, StringComparison.Ordinal))
            .ToList();
    }

    foreach (var element in candidates)
    {
        if (element.Current.IsOffscreen || element.Current.BoundingRectangle.IsEmpty)
        {
            continue;
        }

        Activate(window.Handle);
        var how = "鼠标";
        if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
        {
            ((InvokePattern)pattern).Invoke();
            how = "Invoke";
        }
        else if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pattern))
        {
            ((SelectionItemPattern)pattern).Select();
            how = "Select";
        }
        else if (element.TryGetCurrentPattern(TogglePattern.Pattern, out pattern))
        {
            ((TogglePattern)pattern).Toggle();
            how = "Toggle";
        }
        else
        {
            var rect = element.Current.BoundingRectangle;
            ClickAt(new Point((int)(rect.Left + rect.Width / 2), (int)(rect.Top + rect.Height / 2)));
        }

        Console.WriteLine($"已点击 {element.Current.ControlType.ProgrammaticName.Replace("ControlType.", string.Empty, StringComparison.Ordinal)}“{name}”（{how}）");
        return 0;
    }

    Console.Error.WriteLine($"没有找到可点击的“{name}”，同名控件共 {candidates.Count} 个。");
    return 1;
}

static Condition? MatchControlType(string? name)
{
    if (string.IsNullOrEmpty(name))
    {
        return null;
    }

    var prefix = "ControlType." + name;
    var wanted = new[] { ControlType.Button, ControlType.ListItem, ControlType.Hyperlink, ControlType.CheckBox, ControlType.RadioButton,
        ControlType.TabItem, ControlType.MenuItem, ControlType.DataItem, ControlType.TreeItem, ControlType.Custom, ControlType.Text,
        ControlType.ComboBox, ControlType.Edit, ControlType.Image, ControlType.Group, ControlType.List, ControlType.DataGrid }
        .FirstOrDefault(type => type.ProgrammaticName.Equals(prefix, StringComparison.OrdinalIgnoreCase));

    if (wanted is null)
    {
        Console.Error.WriteLine("不认识的控件类型：" + name);
        return null;
    }

    return new PropertyCondition(AutomationElement.ControlTypeProperty, wanted);
}

static void ClickAt(Point point)
{
    _ = Native.GetCursorPos(out var previous);
    _ = Native.SetCursorPos(point.X, point.Y);
    Thread.Sleep(120);
    Native.MouseEvent(Native.MouseEventLeftDown, 0, 0, 0, UIntPtr.Zero);
    Native.MouseEvent(Native.MouseEventLeftUp, 0, 0, 0, UIntPtr.Zero);
    Thread.Sleep(150);
    _ = Native.SetCursorPos(previous.X, previous.Y);
}

static int Close()
{
    if (FindApp() is not { } app)
    {
        Console.WriteLine("界面程序没有在运行。");
        return 0;
    }

    if (!app.CloseMainWindow())
    {
        Console.Error.WriteLine("界面程序没有接受关闭请求。");
        return 1;
    }

    if (app.WaitForExit(5000))
    {
        Console.WriteLine("界面程序已关闭。");
        return 0;
    }

    app.Kill();
    app.WaitForExit(5000);
    Console.WriteLine("界面程序没有响应关闭请求，已强制结束。");
    return 0;
}

internal static class Native
{
    public const int ShowWindowRestore = 9;
    public const uint MouseEventLeftDown = 0x0002;
    public const uint MouseEventLeftUp = 0x0004;
    public const uint MouseEventWheel = 0x0800;

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll", EntryPoint = "mouse_event")]
    public static extern void MouseEvent(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);
}
