namespace Win10Clean.Core.Rules;

/// <summary>规则目录。新增类别只改这里，不需要动服务或界面。</summary>
public interface IRuleCatalog
{
    IReadOnlyList<JunkRule> All { get; }

    JunkRule? Find(string categoryId);
}

public sealed class BuiltInRuleCatalog : IRuleCatalog
{
    public IReadOnlyList<JunkRule> All { get; } =
    [
        new JunkRule(
            "userTemp", "临时文件", "程序运行时留在临时目录里的文件，超过 1 天的可以安全清理。", "\uE74D",
            JunkScope.User,
            [new JunkTarget(@"%USERPROFILE%\AppData\Local\Temp")],
            TimeSpan.FromDays(1)),

        new JunkRule(
            "userInetCache", "Internet 缓存", "浏览器和系统组件下载的网页缓存，清理后会按需重新下载。", "\uE774",
            JunkScope.User,
            [new JunkTarget(@"%USERPROFILE%\AppData\Local\Microsoft\Windows\INetCache")],
            TimeSpan.FromDays(7)),

        new JunkRule(
            "userShaderCache", "着色器缓存", "游戏和图形程序生成的着色器缓存，清理后会自动重建。", "\uE895",
            JunkScope.User,
            [new JunkTarget(@"%USERPROFILE%\AppData\Local\D3DSCache")],
            TimeSpan.FromDays(7)),

        new JunkRule(
            "userCrashDumps", "崩溃转储", "程序崩溃时生成的调试转储，只用于排查问题，可以安全清理。", "\uE7BA",
            JunkScope.User,
            [new JunkTarget(@"%USERPROFILE%\AppData\Local\CrashDumps", "*.dmp")],
            TimeSpan.FromDays(1)),

        new JunkRule(
            "userErrorReports", "错误报告存档", "Windows 错误报告在本地留下的存档。", "\uE783",
            JunkScope.User,
            [
                new JunkTarget(@"%USERPROFILE%\AppData\Local\Microsoft\Windows\WER\ReportArchive"),
                new JunkTarget(@"%USERPROFILE%\AppData\Local\Microsoft\Windows\WER\ReportQueue"),
            ],
            TimeSpan.FromDays(7)),

        new JunkRule(
            "systemTemp", "系统临时文件", "Windows 自身在系统临时目录中留下的文件。", "\uEDA2",
            JunkScope.Machine,
            [new JunkTarget(@"%WINDIR%\Temp")],
            TimeSpan.FromDays(1)),

        new JunkRule(
            "windowsUpdateCache", "Windows 更新缓存", "已安装更新的下载缓存，清理后需要时系统会重新下载。", "\uE896",
            JunkScope.Machine,
            [new JunkTarget(@"%WINDIR%\SoftwareDistribution\Download")],
            TimeSpan.FromDays(10)),

        new JunkRule(
            "systemLogs", "系统日志文件", "Windows 组件写入的日志文件，超过 7 天的可以清理。", "\uE7C3",
            JunkScope.Machine,
            [new JunkTarget(@"%WINDIR%\Logs", "*.log")],
            TimeSpan.FromDays(7)),
    ];

    public JunkRule? Find(string categoryId) =>
        All.FirstOrDefault(rule => string.Equals(rule.CategoryId, categoryId, StringComparison.Ordinal));
}
