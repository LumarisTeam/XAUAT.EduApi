namespace XAUAT.EduApi.Logging;

/// <summary>
/// <c>GET /Logs</c> 的分页响应。PaymentAPI 的 <c>/logs</c> 返回同一形状，
/// 因此 <c>source=payment</c> 可以直接反序列化成本类型再原样返回。
/// </summary>
public sealed record LogPageResponse(
    int Page,
    int PageSize,
    int Total,
    int TotalPages,
    IReadOnlyList<LogEntry> Items);
