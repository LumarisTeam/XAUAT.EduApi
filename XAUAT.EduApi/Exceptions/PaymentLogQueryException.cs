namespace XAUAT.EduApi.Exceptions;

/// <summary>
/// PaymentAPI 日志接口不可用或鉴权失败。
/// <see cref="StatusCode"/> 会被 <c>LogsController</c> 直接用作响应码：
/// 401 透传（提示两边 <c>LOG_VIEW_TOKEN</c> 不一致），其余映射为 502。
/// </summary>
public sealed class PaymentLogQueryException(int statusCode, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public int StatusCode { get; } = statusCode;
}
