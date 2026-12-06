namespace Win10Clean.Core.Errors;

/// <summary>所有对外暴露的错误码。客户端只依赖这些常量来映射提示文案。</summary>
public static class ErrorCodes
{
    public const string InvalidRequest = "invalid_request";
    public const string UnknownAction = "unknown_action";
    public const string UnknownCategory = "unknown_category";
    public const string ElevationRequired = "elevation_required";
    public const string Unauthorized = "unauthorized";
    public const string Cancelled = "cancelled";
    public const string ServiceUnavailable = "service_unavailable";
    public const string ConnectionLost = "connection_lost";
    public const string InternalError = "internal_error";
}
