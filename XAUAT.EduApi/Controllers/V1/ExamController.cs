using XAUAT.EduApi.Exceptions;
using EduApi.Data.Models;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Mvc;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Filters;
using XAUAT.EduApi.Localization;
using XAUAT.EduApi.Services;

namespace XAUAT.EduApi.Controllers.V1;

[ApiController]
[Route("v1/exam")]
[Produces("application/json")]
[Consumes("application/json")]
[ServiceFilter(typeof(EduCrawlerRateLimitFilter))]
[EnableRateLimiting("EduCrawler")]
public class ExamController(
    IExamService examService,
    ILogger<ExamController> logger,
    ILanguageResolver languageResolver,
    IApiMessageLocalizer messageLocalizer)
    : V1ControllerBase(languageResolver, messageLocalizer)
{
    [HttpGet]
    [AssistantRead(UserDataScopes.Exams)]
    [ProducesResponseType(typeof(ApiResponse<List<ExamInfo>>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<ApiResponse<List<ExamInfo>>>> GetExamArrangements(string? studentId)
    {
        if (HttpContext.Features.Get<AssistantGrants.Session>() is { } session)
            return await ReadLiveAsync(session);

        try
        {
            var cookie = Request.GetEduAuthCookie();
            var requestStudentIds = HttpContext.GetResolvedStudentIds();
            var result = await examService.GetExamArrangementsAsync(cookie, studentId, Language, requestStudentIds);
            if (result.Error != null)
                return Ok(ErrorResponse(ApiCodes.DataFetchFailed, result.Error));
            return Ok(SuccessListResponse(result.Exams));
        }
        catch (Exceptions.StudentCooldownException)
        {
            return RateLimited(ApiMessageKey.EduSystemRateLimited);
        }
        catch (Exceptions.UnAuthenticationError)
        {
            return Unauthorized(ErrorResponse(ApiCodes.AuthFailed,
                Message(ApiMessageKey.AuthenticationFailed)));
        }
        catch (Exceptions.RateLimitException)
        {
            return RateLimited(ApiMessageKey.EduSystemRateLimited);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to get exam arrangements");
            return StatusCode(StatusCodes.Status500InternalServerError,
                ErrorResponse(ApiCodes.DataFetchFailed, Message(ApiMessageKey.ExamFetchFailed)));
        }
    }

    private async Task<ActionResult> ReadLiveAsync(AssistantGrants.Session session)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(session.Request, HttpContext.RequestAborted);
        try
        {
            var data = await examService.GetLiveAsync(session.Cookie, session.Student, stop.Token);
            if (data.Error != null || data.IsUnconfirmed) return ExamUnavailable("unconfirmed");
            var items = data.Exams.Select(item =>
            {
                var (start, end) = ExamService.ParseExamTimeRange(item.Time);
                if (start.Date != end.Date || end <= start || string.IsNullOrWhiteSpace(item.Name) ||
                    string.IsNullOrWhiteSpace(item.Location)) throw new FormatException();
                return new { name = item.Name, time = FormattableString.Invariant($"{start:yyyy-MM-dd HH:mm}-{end:HH:mm}"), location = item.Location };
            }).ToList();
            return Ok(SuccessListResponse(items));
        }
        catch (UnAuthenticationError) { return Unauthorized(ErrorResponse(ApiCodes.AuthFailed, "school_session_expired")); }
        catch (Exception ex) when (ex is RateLimitException or StudentCooldownException) { return RateLimited(ApiMessageKey.EduSystemRateLimited); }
        catch (Exception ex)
        {
            return ExamUnavailable(ex switch
            {
                OperationCanceledException => "cancelled",
                HttpRequestException => "school_transport",
                FormatException => "invalid_exam_fields",
                InvalidDataException { InnerException: not null } => "school_page_parse",
                InvalidDataException => "school_http",
                _ => "unexpected"
            });
        }
    }

    private ObjectResult ExamUnavailable(string reason)
    {
        logger.LogWarning("Assistant exam_unavailable reason={Reason}", reason);
        return StatusCode(503, ErrorResponse(ApiCodes.DataFetchFailed, "exam_unavailable"));
    }
}
