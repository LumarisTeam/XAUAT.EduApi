using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Filters;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Localization;
using XAUAT.EduApi.Services;

namespace XAUAT.EduApi.Controllers.V1;

[Route("v1/assistant/data")]
[ServiceFilter(typeof(EduCrawlerRateLimitFilter))]
[EnableRateLimiting("EduCrawler")]
public sealed class AssistantDataController(ILanguageResolver language, IApiMessageLocalizer messages)
    : V1ControllerBase(language, messages)
{
    [HttpGet("courses"), AssistantRead(UserDataScopes.Courses)]
    public Task<IActionResult> Courses([FromServices] ICourseService courses, [FromServices] IInfoService info) =>
        Read(async (session, _) =>
        {
            if (!SemesterWeekMath.TryGetWeekAnchor(info.GetTime().StartTime, out var anchor))
                throw new InvalidDataException();
            var items = await courses.GetCoursesAsync(session.Student, session.Cookie);
            return items.Select(x => new
            {
                name = x.CourseName, x.Room, x.StartUnit, x.EndUnit,
                dates = x.WeekIndexes.Select(w => SemesterWeekMath.GetDate(anchor, w, x.Weekday)
                    .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)).ToArray()
            }).ToList();
        });

    [HttpGet("scores"), AssistantRead(UserDataScopes.Scores)]
    public Task<IActionResult> Scores([FromServices] IScoreService scores) =>
        Read(async (session, _) =>
        {
            var terms = await scores.GetConfirmedScoresAsync(session.Student, session.Cookie, DateTime.UtcNow.AddSeconds(10));
            return terms.SelectMany(t => t.Scores.Select(x => new
            {
                t.Semester, x.Name, x.LessonCode, x.Grade, x.Gpa, x.Credit, x.IsMinor
            })).ToList();
        });

    [HttpGet("program"), AssistantRead(UserDataScopes.Program)]
    public Task<IActionResult> ProgramCourses([FromServices] IProgramService programs) =>
        Read(async (session, _) =>
            (await programs.GetConfirmedTrainProgramAsync(session.Cookie, session.Student))
                .Select(x => new { x.Name, x.Credits, x.TermStr, x.CourseTypeName }).ToList());

    [HttpGet("rooms/{campus:int}/{date}/{first:int}/{last:int}"), AssistantRead(AssistantGrants.Rooms)]
    public Task<IActionResult> Rooms(int campus, string date, int first, int last, [FromServices] IClassroomService rooms) =>
        Read(async (session, ct) =>
        {
            if (campus is < 2 or > 4 || first < 1 || last < first || last > 16 || !ModelState.IsValid)
                throw new ArgumentException();
            var ids = HttpContext.GetResolvedStudentIds();
            var filters = await rooms.GetFiltersAsync(campus, session.Cookie, ids, ct);
            if (filters.Units.Count < last) throw new ArgumentException();
            var result = await rooms.QueryFreeRoomsAsync(new()
            {
                CampusId = campus, Date = date,
                Units = filters.Units.Skip(first - 1).Take(last - first + 1).Select(u => u.Value).ToList()
            }, session.Cookie, ids, ct);
            return result.Select(x => new { x.Name, x.BuildingName, x.Seats }).ToList();
        });

    private async Task<IActionResult> Read<T>(Func<AssistantGrants.Session, CancellationToken, Task<List<T>>> fetch)
    {
        if (HttpContext.Features.Get<AssistantGrants.Session>() is not { } session)
            return StatusCode(403);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(session.Request, HttpContext.RequestAborted);
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            var items = await fetch(session, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            return Ok(SuccessListResponse(items));
        }
        catch (UnAuthenticationError) { return Unauthorized(ErrorResponse(ApiCodes.AuthFailed, "school_session_expired")); }
        catch (Exception ex) when (ex is RateLimitException or StudentCooldownException)
        {
            return RateLimited(ApiMessageKey.EduSystemRateLimited);
        }
        catch (Exception) { return StatusCode(502, ErrorResponse(ApiCodes.DataFetchFailed, "academic_unavailable")); }
    }
}
