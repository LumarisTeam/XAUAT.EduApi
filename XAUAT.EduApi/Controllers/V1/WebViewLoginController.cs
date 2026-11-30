using EduApi.Data.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Localization;

namespace XAUAT.EduApi.Controllers.V1;

/// <summary>
/// WebView 登录：客户端在 WebView 中自行完成学校统一认证，API 只提供登录地址与 cookie 校验。
/// <para>
/// 仅支持本科生教务（<c>swjw.xauat.edu.cn</c>）：<c>x-loginMode: 1</c>（研究生）返回 400，
/// 不静默回落到本科生地址。
/// </para>
/// </summary>
[ApiController]
[Route("v1/login/webview")]
[Produces("application/json")]
[Consumes("application/json")]
public sealed class WebViewLoginController(
    IWebViewLoginService webViewLoginService,
    ILogger<WebViewLoginController> logger,
    ILanguageResolver languageResolver,
    IApiMessageLocalizer messageLocalizer)
    : V1ControllerBase(languageResolver, messageLocalizer)
{
    /// <summary>获取 WebView 应打开的 CAS 登录地址。</summary>
    /// <remarks>
    /// 客户端直接在 WebView 中打开返回的 <c>url</c>，由用户完成统一认证（含 MFA / 改密 / 扫码）。
    /// 仅支持本科生教务系统；<c>x-loginMode: 1</c> 返回 400。
    /// </remarks>
    [HttpGet("url")]
    [ProducesResponseType(typeof(ApiResponse<WebViewLoginUrlResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    public ActionResult<ApiResponse<WebViewLoginUrlResponse>> GetLoginUrl()
    {
        if (ValidateLoginMode() is { } error)
        {
            return error;
        }

        return Ok(SuccessResponse(webViewLoginService.GetLoginUrl()));
    }

    /// <summary>校验 WebView 登录后拿到的教务 cookie，并反解学号。</summary>
    /// <remarks>
    /// cookie 通过 <c>xauat</c> 头（或含 <c>__pstsid__</c> 的标准 <c>Cookie</c> 头）传入。
    /// <b>只接受 <c>Path=/student</c> 的教务会话 cookie</b>（<c>__pstsid__</c> / <c>SESSION</c>）；
    /// 根路径或其它系统下的同名 cookie 会返回 401。
    /// 只校验、不保存 cookie；后续业务接口继续带同一个头。仅支持本科生教务系统。
    /// </remarks>
    [HttpGet("status")]
    [EnableRateLimiting("EduCrawler")]
    [ProducesResponseType(typeof(ApiResponse<WebViewLoginStatusResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status500InternalServerError)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<ApiResponse<WebViewLoginStatusResponse>>> GetStatus()
    {
        // 响应随 xauat 头变化，不能让任何中间缓存把它当成同一路径的公共结果缓存住
        Response.Headers.CacheControl = "no-store";

        if (ValidateLoginMode() is { } error)
        {
            return error;
        }

        var cookie = Request.GetEduAuthCookie();
        if (string.IsNullOrWhiteSpace(cookie))
        {
            return BadRequest(ErrorResponse(ApiCodes.ParamError, Message(ApiMessageKey.WebViewCookieRequired)));
        }

        try
        {
            var result = await webViewLoginService.ValidateAsync(cookie);
            logger.LogInformation("WebView 登录校验成功，学号 {StudentId}", result.StudentId);
            return Ok(SuccessResponse(result));
        }
        catch (UnAuthenticationError)
        {
            logger.LogWarning("WebView 登录校验失败：cookie 无效或已过期");
            return Unauthorized(ErrorResponse(ApiCodes.AuthFailed, Message(ApiMessageKey.AuthenticationFailed)));
        }
        catch (RateLimitException ex)
        {
            return RateLimited(ApiMessageKey.EduSystemRateLimited, ex.RetryAfterSeconds);
        }
        catch (TaskCanceledException ex)
        {
            // GetCode 没有 CancellationToken，超时只可能来自 DefaultClient
            logger.LogWarning(ex, "WebView 登录校验超时");
            return StatusCode(StatusCodes.Status502BadGateway,
                ErrorResponse(ApiCodes.UpstreamError, Message(ApiMessageKey.EduSystemAccessFailed)));
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "WebView 登录校验时上游不可达");
            return StatusCode(StatusCodes.Status502BadGateway,
                ErrorResponse(ApiCodes.UpstreamError, Message(ApiMessageKey.EduSystemAccessFailed)));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "WebView 登录校验失败");
            return StatusCode(StatusCodes.Status500InternalServerError,
                ErrorResponse(ApiCodes.InternalError, Message(ApiMessageKey.InternalServerError)));
        }
    }

    /// <summary>
    /// 校验 <c>x-loginMode</c>。返回非 null 表示应直接返回该错误结果。
    /// </summary>
    private ActionResult? ValidateLoginMode()
    {
        if (!Request.TryGetEduSystemMode(out var mode))
        {
            return BadRequest(ErrorResponse(ApiCodes.ParamError, Message(ApiMessageKey.InvalidLoginMode)));
        }

        if (mode == EduSystemMode.Graduate)
        {
            return BadRequest(ErrorResponse(ApiCodes.ParamError,
                Message(ApiMessageKey.WebViewUndergraduateOnly)));
        }

        return null;
    }
}
