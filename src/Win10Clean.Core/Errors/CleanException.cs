namespace Win10Clean.Core.Errors;

/// <summary>
/// 可预期错误的基类。<see cref="Code"/> 会原样发给客户端，<see cref="Exception.Message"/> 是可以给用户看的说明。
/// 未预期的异常不应被包装成这个类型，它们由全局处理器统一转成 internal_error。
/// </summary>
public class CleanException : Exception
{
    public CleanException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public string Code { get; }
}

public sealed class InvalidRequestException(string message)
    : CleanException(ErrorCodes.InvalidRequest, message);

public sealed class UnknownCategoryException(string categoryId)
    : CleanException(ErrorCodes.UnknownCategory, $"未知的清理类别：{categoryId}。");

public sealed class ElevationRequiredException()
    : CleanException(ErrorCodes.ElevationRequired, "清理系统级类别需要以管理员身份运行的客户端。");
