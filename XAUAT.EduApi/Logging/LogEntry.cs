using System.Text.Json.Serialization;

namespace XAUAT.EduApi.Logging;

/// <param name="Properties">
/// 结构化属性（RequestPath、RequestId 等）的 JSON。只落库供排障，不进 <c>/Logs</c> 响应：
/// 响应形状与 PaymentAPI 的 <c>/logs</c> 是同一份契约。
/// </param>
public sealed record LogEntry(
    DateTimeOffset Timestamp,
    string Level,
    string Message,
    string? Source,
    string? Exception,
    [property: JsonIgnore] string? Properties = null);
