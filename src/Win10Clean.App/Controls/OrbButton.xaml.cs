using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Win10Clean.App.Controls;

/// <summary>页面顶部的大圆形按钮：显示主操作，工作时有转圈的进度环。</summary>
public partial class OrbButton : UserControl
{
    private const double Radius = 84.5;
    private const double Center = 88;

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(OrbButton), new PropertyMetadata(string.Empty, OnVisualPropertyChanged));

    public static readonly DependencyProperty SubtitleProperty = DependencyProperty.Register(
        nameof(Subtitle), typeof(string), typeof(OrbButton), new PropertyMetadata(string.Empty, OnVisualPropertyChanged));

    /// <summary>NaN 不显示进度环；0 到 1 是确定的进度；负数是不确定进度（转圈）。</summary>
    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(OrbButton), new PropertyMetadata(double.NaN, OnVisualPropertyChanged));

    public static readonly DependencyProperty CommandProperty = DependencyProperty.Register(
        nameof(Command), typeof(ICommand), typeof(OrbButton), new PropertyMetadata(null, OnCommandChanged));

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Subtitle
    {
        get => (string)GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    public ICommand? Command
    {
        get => (ICommand?)GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    public OrbButton()
    {
        InitializeComponent();
    }

    private static void OnVisualPropertyChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs args)
    {
        ((OrbButton)dependencyObject).UpdateVisual();
    }

    private static void OnCommandChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs args)
    {
        var control = (OrbButton)dependencyObject;
        if (args.OldValue is ICommand oldCommand)
        {
            oldCommand.CanExecuteChanged -= control.OnCanExecuteChanged;
        }

        if (args.NewValue is ICommand newCommand)
        {
            newCommand.CanExecuteChanged += control.OnCanExecuteChanged;
        }

        control.Cursor = Cursors.Hand;
    }

    private void OnCanExecuteChanged(object? sender, EventArgs args)
    {
    }

    private void UpdateVisual()
    {
        if (TitleText is null || ProgressArc is null || Spin is null)
        {
            return;
        }

        TitleText.Text = Title;
        SubtitleText.Text = Subtitle;

        Spin.BeginAnimation(RotateTransform.AngleProperty, null);
        if (double.IsNaN(Progress))
        {
            ProgressArc.Visibility = Visibility.Collapsed;
            return;
        }

        ProgressArc.Visibility = Visibility.Visible;
        if (Progress < 0)
        {
            SetArc(100);
            Spin.BeginAnimation(
                RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever });
        }
        else
        {
            SetArc(Math.Clamp(Progress, 0, 1) * 360);
        }
    }

    // 从正上方开始顺时针画一段弧。整圈要拆成两段，否则起点和终点重合画不出来。
    private void SetArc(double sweepDegrees)
    {
        var geometry = new StreamGeometry();
        var context = geometry.Open();
        context.BeginFigure(PointAt(0), false, false);
        if (sweepDegrees >= 359.9)
        {
            context.ArcTo(PointAt(180), new Size(Radius, Radius), 0, false, SweepDirection.Clockwise, true, true);
            context.ArcTo(PointAt(360), new Size(Radius, Radius), 0, false, SweepDirection.Clockwise, true, true);
        }
        else
        {
            context.ArcTo(PointAt(sweepDegrees), new Size(Radius, Radius), 0, sweepDegrees > 180, SweepDirection.Clockwise, true, true);
        }

        geometry.Freeze();
        ProgressArc.Data = geometry;
    }

    private static Point PointAt(double degrees)
    {
        var radians = degrees * Math.PI / 180;
        return new Point(Center + Radius * Math.Sin(radians), Center - Radius * Math.Cos(radians));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (Command?.CanExecute(null) == true)
        {
            Command.Execute(null);
        }
    }
}
