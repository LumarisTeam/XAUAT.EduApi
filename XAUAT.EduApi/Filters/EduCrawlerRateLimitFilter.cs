using EduApi.Data.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using XAUAT.EduApi.Controllers.V1;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Localization;
using XAUAT.EduApi.Services;

namespace XAUAT.EduApi.Filters;

/// <summary>
/// 教务抓取接口的公共关卡：检查学生维度的限流冷却，并核实请求中的学籍 ID 属于当前会话。
/// 任何接收学籍 ID 的接口都必须挂上它。
/// </summary>
public class EduCrawlerRateLimitFilter(
    IStudentRateLimitState rateLimitState,
    ICookieCodeService cookieCodeService,
    StudentOwnershipVerifier ownership,
    ILanguageResolver languageResolver,
    IApiMessageLocalizer messageLocalizer,
    ILogger<EduCrawlerRateLimitFilter> logger) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var session = context.HttpContext.Features.Get<AssistantGrants.Session>();
        var cookie = session?.Cookie ?? context.HttpContext.Request.GetEduAuthCookie();
        var cookieIdentity = HttpContextStudentExtensions.CreateCookieRateLimitIdentity(cookie);
        if (cookieIdentity is not null &&
            rateLimitState.TryGetBlockedUntil(cookieIdentity, out var cookieBlockedUntil))
        {
            throw new StudentCooldownException(cookieIdentity, cookieBlockedUntil);
        }

        var studentIds = session != null ? HttpContextStudentExtensions.ParseStudentIds(session.Student)
            : await ResolveStudentIdsAsync(context, cookie, cookieIdentity);
        var rateLimitKeys = HttpContextStudentExtensions.CreateRateLimitStateKeys(studentIds);

        context.HttpContext.SetResolvedStudentIds(studentIds);
        context.HttpContext.SetResolvedRateLimitKeys(rateLimitKeys);

        foreach (var rateLimitKey in rateLimitKeys)
        {
            if (!rateLimitState.TryGetBlockedUntil(rateLimitKey, out var blockedUntil))
            {
                continue;
            }

            throw new StudentCooldownException(rateLimitKey, blockedUntil);
        }

        var rejection = await RejectUnlessOwnerAsync(context, cookie, cookieIdentity);
        if (rejection != null)
        {
            context.Result = rejection;
            return;
        }

        await next();
    }

    /// <summary>请求指明的学籍 ID；没有指明时返回 null，此时数据只由会话决定。</summary>
    private static string? RequestedStudentIds(ActionExecutingContext context)
    {
        if (context.ActionArguments.TryGetValue("studentId", out var studentId)) return studentId as string;
        return context.Controller.GetType().Name == "ProgramController" &&
               context.ActionArguments.TryGetValue("id", out var id)
            ? id as string
            : null;
    }

    private async Task<IActionResult?> RejectUnlessOwnerAsync(
        ActionExecutingContext context, string cookie, string? cookieIdentity)
    {
        var requested = RequestedStudentIds(context);
        if (string.IsNullOrEmpty(requested)) return null;

        // 研究生系统的会话不能在本科教务里核实。它只有课表接口，结果由会话决定并按会话缓存，学号不参与取数。
        if (context.Controller.GetType().Name == "CourseController" &&
            context.HttpContext.Request.TryGetEduSystemMode(out var mode) && mode == EduSystemMode.Graduate) return null;

        try
        {
            switch (await ownership.VerifyAsync(cookie, requested))
            {
                case StudentOwnership.Owned:
                    return null;
                case StudentOwnership.NotSignedIn:
                    return Reject(context, StatusCodes.Status401Unauthorized, ApiCodes.AuthFailed, ApiMessageKey.AuthenticationFailed);
                default:
                    logger.LogWarning("拒绝读取不属于当前会话的学籍数据: {Path}", context.HttpContext.Request.Path);
                    return Reject(context, StatusCodes.Status403Forbidden, ApiCodes.AuthFailed, ApiMessageKey.AuthenticationFailed);
            }
        }
        catch (UnAuthenticationError)
        {
            return Reject(context, StatusCodes.Status401Unauthorized, ApiCodes.AuthFailed, ApiMessageKey.AuthenticationFailed);
        }
        catch (RateLimitException) when (cookieIdentity is not null)
        {
            var cooldown = rateLimitState.MarkRateLimited(cookieIdentity);
            throw new StudentCooldownException(cookieIdentity, DateTimeOffset.UtcNow.Add(cooldown));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // 无法核实时宁可失败，也不返回可能属于别人的缓存。
            logger.LogWarning(ex, "教务系统不可用，无法核实学籍归属: {Path}", context.HttpContext.Request.Path);
            return Reject(context, StatusCodes.Status502BadGateway, ApiCodes.UpstreamError, ApiMessageKey.InternalServerError);
        }
    }

    /// <summary>沿用各接口原有的错误格式。</summary>
    private ObjectResult Reject(ActionExecutingContext context, int status, int code, string key)
    {
        var message = messageLocalizer.Get(languageResolver.Resolve(context.HttpContext), key);
        object body = context.Controller switch
        {
            V1ControllerBase => new ApiResponse<object> { Data = null, Code = code, Message = message },
            Controllers.Old.CourseController => new CourseErrorResponse { Success = false, Message = message },
            _ => message
        };
        return new ObjectResult(body) { StatusCode = status };
    }

    private async Task<string[]> ResolveStudentIdsAsync(
        ActionExecutingContext context, string cookie, string? cookieIdentity)
    {
        var controllerName = context.Controller.GetType().Name;
        var identities = new List<string>();
        if (!string.IsNullOrWhiteSpace(cookieIdentity))
        {
            identities.Add(cookieIdentity);
        }

        if (context.ActionArguments.TryGetValue("studentId", out var studentIdArg))
        {
            identities.AddRange(HttpContextStudentExtensions.ParseStudentIds(studentIdArg as string));
            return identities.Distinct(StringComparer.Ordinal).ToArray();
        }

        if (controllerName == "ProgramController" &&
            context.ActionArguments.TryGetValue("id", out var idArg))
        {
            identities.AddRange(HttpContextStudentExtensions.ParseStudentIds(idArg as string));
            return identities.Distinct(StringComparer.Ordinal).ToArray();
        }

        if (string.IsNullOrWhiteSpace(cookie))
        {
            return identities.Distinct(StringComparer.Ordinal).ToArray();
        }

        try
        {
            var resolvedStudentIds = await cookieCodeService.GetCode(cookie);
            identities.AddRange(HttpContextStudentExtensions.ParseStudentIds(resolvedStudentIds));
        }
        catch (RateLimitException) when (cookieIdentity is not null)
        {
            var cooldown = rateLimitState.MarkRateLimited(cookieIdentity);
            throw new StudentCooldownException(cookieIdentity, DateTimeOffset.UtcNow.Add(cooldown));
        }
        catch
        {
        }

        return identities.Distinct(StringComparer.Ordinal).ToArray();
    }
}
