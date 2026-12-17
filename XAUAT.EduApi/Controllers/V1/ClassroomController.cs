using EduApi.Data.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Filters;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Localization;
using XAUAT.EduApi.Services;

namespace XAUAT.EduApi.Controllers.V1;

/// <summary>空教室查询（教务 room-free）。</summary>
[ApiController]
[Route("v1/classroom")]
[Produces("application/json")]
[ServiceFilter(typeof(EduCrawlerRateLimitFilter))]
[EnableRateLimiting("EduCrawler")]
public sealed class ClassroomController(
    IClassroomService classroom,
    ILogger<ClassroomController> logger,
    ILanguageResolver languageResolver,
    IApiMessageLocalizer messageLocalizer)
    : V1ControllerBase(languageResolver, messageLocalizer)
{
    /// <summary>筛选表单数据：校区、教室类型（静态）与该校区的节次、教学楼。</summary>
    [HttpGet("filters")]
    [ProducesResponseType(typeof(ApiResponse<ClassroomFiltersResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status502BadGateway)]
    public Task<IActionResult> GetFilters([FromQuery] int campusId, CancellationToken ct) =>
        ExecuteAsync(
            async () => SuccessResponse(await classroom.GetFiltersAsync(
                campusId,
                Request.GetEduAuthCookie(),
                HttpContext.GetResolvedStudentIds(),
                ct)),
            ct);

    /// <summary>按日期查询空闲教室。</summary>
    [HttpPost("free-rooms")]
    [ProducesResponseType(typeof(ApiResponse<List<FreeRoom>>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status502BadGateway)]
    public Task<IActionResult> QueryFreeRooms([FromBody] FreeRoomQueryRequest? request, CancellationToken ct)
    {
        if (request is null)
        {
            return Task.FromResult<IActionResult>(
                BadRequest(ErrorResponse(ApiCodes.ParamError, "请求参数不能为空")));
        }

        return ExecuteAsync(
            async () => SuccessListResponse(await classroom.QueryFreeRoomsAsync(
                request,
                Request.GetEduAuthCookie(),
                HttpContext.GetResolvedStudentIds(),
                ct)),
            ct);
    }

    private async Task<IActionResult> ExecuteAsync<T>(Func<Task<ApiResponse<T>>> operation, CancellationToken ct)
    {
        try
        {
            return Ok(await operation());
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ErrorResponse(ApiCodes.ParamError, ex.Message));
        }
        catch (UnAuthenticationError)
        {
            return Unauthorized(ErrorResponse(ApiCodes.AuthFailed, Message(ApiMessageKey.AuthenticationFailed)));
        }
        catch (StudentCooldownException)
        {
            return RateLimited(ApiMessageKey.EduSystemRateLimited);
        }
        catch (RateLimitException)
        {
            return RateLimited(ApiMessageKey.EduSystemRateLimited);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "空教室上游请求失败");
            return StatusCode(
                StatusCodes.Status502BadGateway,
                ErrorResponse(ApiCodes.UpstreamError, "空教室服务暂不可用"));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "空教室查询失败");
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                ErrorResponse(ApiCodes.InternalError, "空教室查询失败"));
        }
    }
}
