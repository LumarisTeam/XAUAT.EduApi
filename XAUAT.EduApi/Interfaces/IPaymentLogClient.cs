using XAUAT.EduApi.Logging;

namespace XAUAT.EduApi.Interfaces;

/// <summary>
/// 查询 XAUAT.PaymentAPI 的 <c>GET /logs</c>。
/// </summary>
public interface IPaymentLogClient
{
    /// <param name="token">调用方提供的日志查看令牌，原样转发给 PaymentAPI。</param>
    /// <exception cref="Exceptions.PaymentLogQueryException">PaymentAPI 不可达、鉴权失败或返回异常状态。</exception>
    Task<LogPageResponse> QueryAsync(
        int page,
        int pageSize,
        string? level,
        string? search,
        string? token,
        CancellationToken cancellationToken = default);
}
