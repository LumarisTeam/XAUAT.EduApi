using System.Net;
using System.Text;
using System.Text.Json;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Logging;

namespace XAUAT.EduApi.Services;

/// <summary>
/// <see cref="IPaymentLogClient"/> 的实现：读取 PaymentAPI 的内存日志缓冲。
/// <para>
/// 只做只读转发，不缓存也不重试：日志查看是运维功能，拿到的应是"此刻"的快照，
/// 重试只会让一次超时变成多次等待。
/// </para>
/// </summary>
public sealed class HttpPaymentLogClient(HttpClient httpClient) : IPaymentLogClient
{
    /// <summary>PaymentAPI 的 JSON 是 camelCase，反序列化必须大小写不敏感。</summary>
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<LogPageResponse> QueryAsync(
        int page,
        int pageSize,
        string? level,
        string? search,
        string? token,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildPath(page, pageSize, level, search));
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.TryAddWithoutValidation("X-Log-Token", token);
        }

        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new PaymentLogQueryException(
                StatusCodes.Status502BadGateway, $"无法连接 PaymentAPI 日志接口: {ex.Message}", ex);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new PaymentLogQueryException(
                    StatusCodes.Status401Unauthorized,
                    "PaymentAPI 拒绝访问日志接口：请确认两边的 LOG_VIEW_TOKEN 一致");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new PaymentLogQueryException(
                    StatusCodes.Status502BadGateway, $"PaymentAPI 日志接口返回 {(int)response.StatusCode}");
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonSerializer.Deserialize<LogPageResponse>(body, JsonOptions)
                   ?? throw new PaymentLogQueryException(
                       StatusCodes.Status502BadGateway, "PaymentAPI 日志接口返回了空响应");
        }
    }

    private static string BuildPath(int page, int pageSize, string? level, string? search)
    {
        var path = new StringBuilder($"logs?page={page}&pageSize={pageSize}");
        if (!string.IsNullOrWhiteSpace(level))
        {
            path.Append("&level=").Append(Uri.EscapeDataString(level));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            path.Append("&search=").Append(Uri.EscapeDataString(search));
        }

        return path.ToString();
    }
}
