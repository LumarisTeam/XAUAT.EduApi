using Microsoft.AspNetCore.Mvc;
using Serilog.Events;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Logging;

namespace XAUAT.EduApi.Controllers;

[ApiController]
[Route("[controller]")]
[Produces("application/json")]
public sealed class LogsController(ILogStore logStore, IPaymentLogClient paymentLogClient) : ControllerBase
{
    /// <summary>
    /// 查询最近日志。
    /// <paramref name="source"/> 为 <c>payment</c> 时转发到 XAUAT.PaymentAPI 的 <c>/logs</c>，
    /// 缺省或 <c>eduapi</c> 时查询本服务。
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(LogPageResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<LogPageResponse>> GetLogs(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? level = null,
        [FromQuery] string? search = null,
        [FromQuery] string? source = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsAuthorized(out var suppliedToken))
        {
            return Unauthorized();
        }

        if (page < 1 || pageSize is < 1 or > 200)
        {
            return BadRequest("page 必须大于等于 1，pageSize 必须在 1-200 之间");
        }

        if (!TryParseLevel(level, out var minimumLevel))
        {
            return BadRequest("level 必须是 Trace、Debug、Information、Warning、Error 或 Fatal");
        }

        var normalizedSource = string.IsNullOrWhiteSpace(source) ? "eduapi" : source.Trim().ToLowerInvariant();
        switch (normalizedSource)
        {
            case "eduapi":
                var total = logStore.Count(minimumLevel, search);
                var totalPages = (int)Math.Ceiling(total / (double)pageSize);
                return Ok(new LogPageResponse(page, pageSize, total, totalPages,
                    logStore.Query(page, pageSize, minimumLevel, search)));

            case "payment":
                try
                {
                    // 令牌原样转发：PaymentAPI 校验的是同一个 LOG_VIEW_TOKEN。
                    return Ok(await paymentLogClient.QueryAsync(
                        page, pageSize, level, search, suppliedToken, cancellationToken));
                }
                catch (PaymentLogQueryException ex)
                {
                    return StatusCode(ex.StatusCode, ex.Message);
                }

            default:
                return BadRequest("source 必须是 eduapi 或 payment");
        }
    }

    private static bool TryParseLevel(string? level, out LogEventLevel? minimumLevel)
    {
        minimumLevel = null;
        if (string.IsNullOrWhiteSpace(level)) return true;

        if (!Enum.TryParse<LogEventLevel>(level, true, out var parsed)) return false;

        minimumLevel = parsed;
        return true;
    }

    private bool IsAuthorized(out string? suppliedToken)
    {
        suppliedToken = Request.Headers["X-Log-Token"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(suppliedToken) && Request.Headers.Authorization.FirstOrDefault() is { } authorization &&
            authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            suppliedToken = authorization[7..];
        }

        var expected = Environment.GetEnvironmentVariable("LOG_VIEW_TOKEN");
        if (string.IsNullOrWhiteSpace(expected)) return true;
        if (string.IsNullOrWhiteSpace(suppliedToken)) return false;

        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(expected.Trim()),
            System.Text.Encoding.UTF8.GetBytes(suppliedToken.Trim()));
    }
}
