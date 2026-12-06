namespace Win10Clean.Core.Rules;

/// <summary>清理规则作用的对象：当前用户的目录，还是整台机器。</summary>
public enum JunkScope
{
    User,
    Machine,
}

/// <summary>一个清理目标。路径模板只允许使用 <see cref="Scanning.ScanContext"/> 支持的占位符。</summary>
/// <param name="PathTemplate">目录路径模板，例如 %USERPROFILE%\AppData\Local\Temp。</param>
/// <param name="FilePattern">文件名通配符，默认匹配全部文件。</param>
/// <param name="Recursive">是否递归子目录。</param>
public sealed record JunkTarget(string PathTemplate, string FilePattern = "*", bool Recursive = true);

/// <summary>
/// 一个清理类别。规则是代码里的常量，绝不能来自客户端输入：
/// 进程间协议只传类别 ID，这样客户端无法让服务去删任意路径。
/// </summary>
public sealed record JunkRule(
    string CategoryId,
    string Title,
    string Description,
    string IconGlyph,
    JunkScope Scope,
    IReadOnlyList<JunkTarget> Targets,
    TimeSpan MinAge,
    IReadOnlyList<string>? ExcludedFilePatterns = null)
{
    public IReadOnlyList<string> Exclusions => ExcludedFilePatterns ?? Array.Empty<string>();
}
