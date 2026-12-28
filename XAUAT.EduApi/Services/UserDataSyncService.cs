using System.Text.Json;
using EduApi.Data.Models;
using XAUAT.EduApi.Exceptions;

namespace XAUAT.EduApi.Services;

public sealed record SnapshotData<T>(DateTime SyncedAt, T Data);
public sealed record ScopeSync(string Scope, DateTime? SyncedAt, string? Error);

/// <summary>
/// 按权限抓取本人数据并分别发布快照。一项失败只影响这一项，它的旧快照保持不变。
/// </summary>
public class UserDataSyncService(
    UserAccessService keys, ICourseService courses, IExamService exams, IScoreService scores,
    IProgramService programs, CalendarService calendar, ILogger<UserDataSyncService> logger)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromDays(30);

    /// <summary>超过后不再发起新的抓取，留给反向代理常见的 60 秒上限足够余量。已抓到的部分在缓存里，下次很快。</summary>
    internal TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(40);

    /// <param name="sessionLost">解析失败时向学校确认会话是否已经失效，最多调用一次。</param>
    /// <exception cref="UnAuthenticationError">教务会话已失效。</exception>
    /// <exception cref="RateLimitException">还没有任何一项成功时就被学校限流。</exception>
    public async Task<IReadOnlyList<ScopeSync>> SyncAsync(
        string subject, string student, string cookie, IEnumerable<string> scopes, Func<Task<bool>> sessionLost)
    {
        var deadline = DateTime.UtcNow + Budget;
        var sessionChecked = false;
        var limited = false;
        var results = new List<ScopeSync>();
        Task<List<CourseActivity>>? courseTask = null;
        Task<ExamResponse>? examTask = null;
        // 日历与课程、考试共用同一次抓取。
        Task<List<CourseActivity>> Courses() => courseTask ??= courses.GetCoursesAsync(student, cookie);
        Task<ExamResponse> Exams() => examTask ??= exams.GetConfirmedExamArrangementsAsync(cookie, student);

        async Task<string> Fetch(string scope) => scope switch
        {
            UserDataScopes.Courses => Snapshot(await Courses()),
            UserDataScopes.Exams => Snapshot(await Exams()),
            UserDataScopes.Calendar => Snapshot(calendar.Render(await Courses(), WithoutSeats(await Exams()), null)),
            UserDataScopes.Program => Snapshot(await programs.GetConfirmedTrainProgramAsync(cookie, student)),
            UserDataScopes.Progress => Snapshot(await programs.GetModules(cookie, student.Split(','), null, allowCached: true)),
            UserDataScopes.Scores => Snapshot(await scores.GetConfirmedScoresAsync(student, cookie, deadline)),
            _ => throw new ArgumentOutOfRangeException(nameof(scopes), scope, "没有对应的快照")
        };

        foreach (var scope in UserDataScopes.Snapshots(scopes))
        {
            if (limited)
            {
                results.Add(new ScopeSync(scope, null, "rate_limited"));
                continue;
            }
            try
            {
                if (DateTime.UtcNow >= deadline) throw new TimeoutException("本次同步已超过时间上限");
                var payload = await Fetch(scope);
                await keys.SaveSnapshot(subject, scope, payload, SnapshotLifetime);
                results.Add(new ScopeSync(scope, JsonSerializer.Deserialize<SnapshotData<JsonElement>>(payload, Json)!.SyncedAt, null));
            }
            catch (Exception ex) when (ex is RateLimitException or StudentCooldownException)
            {
                if (results.All(r => r.Error != null)) throw;
                limited = true;
                results.Add(new ScopeSync(scope, null, "rate_limited"));
            }
            catch (Exception ex) when (ex is not UnAuthenticationError)
            {
                // 会话过期也可能表现为解析不了的登录页，归咎于上游之前再问一次学校。
                if (ex is not (HttpRequestException or OperationCanceledException or TimeoutException) && !sessionChecked)
                {
                    sessionChecked = true;
                    if (await sessionLost()) throw new UnAuthenticationError();
                }
                logger.LogWarning(ex, "共享数据同步失败: {Scope}", scope);
                results.Add(new ScopeSync(scope, null, "upstream_unavailable"));
            }
        }
        return results;
    }

    private static string Snapshot<T>(T data) => JsonSerializer.Serialize(new SnapshotData<T>(DateTime.UtcNow, data), Json);

    /// <summary>复制一份再去掉座位号，原对象可能还在缓存里。</summary>
    private static ExamResponse WithoutSeats(ExamResponse source) => new()
    {
        CanClick = source.CanClick,
        Error = source.Error,
        Exams = source.Exams.Select(e => new ExamInfo { Name = e.Name, Time = e.Time, Location = e.Location }).ToList()
    };

    /// <summary>用已验证的教务 Cookie 实时读取一项数据，并刷新供失败时回退的快照。</summary>
    private async Task<string?> LivePayloadAsync(string subject, string scope, string cookie)
    {
        var student = UserAccessService.StudentIdsOf(subject);
        if (string.IsNullOrWhiteSpace(student)) return null;
        var payload = scope switch
        {
            UserDataScopes.Courses => Snapshot(await courses.GetCoursesAsync(student, cookie)),
            UserDataScopes.Exams => Snapshot(await exams.GetConfirmedExamArrangementsAsync(cookie, student)),
            UserDataScopes.Program => Snapshot(await programs.GetConfirmedTrainProgramAsync(cookie, student)),
            UserDataScopes.Progress => Snapshot(await programs.GetModules(cookie, student.Split(','), null, allowCached: false)),
            UserDataScopes.Scores => Snapshot(await scores.GetConfirmedScoresAsync(student, cookie, DateTime.UtcNow + Budget)),
            _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "没有对应的实时数据")
        };
        await keys.SaveSnapshot(subject, scope, payload, SnapshotLifetime);
        return payload;
    }

    /// <summary>
    /// 读取密钥有权看到的部分。优先用保存的教务 Cookie 实时获取；教务会话失效或上游失败时
    /// 回退到最近一次快照。没有可用数据时返回 null。
    /// </summary>
    public async Task<object?> ReadAsync(
        string subject, UserDataScope scope, UserAccessRecord key, string? cookie = null)
    {
        string? payload = null;
        if (!string.IsNullOrEmpty(cookie))
        {
            try
            {
                payload = await LivePayloadAsync(subject, scope.Scope, cookie);
            }
            catch (Exception ex)
            {
                logger.LogWarning("实时读取数据失败，回退到已保存数据: {Scope} ({Error})", scope.Scope, ex.GetType().Name);
            }
        }
        payload ??= await keys.ReadSnapshot(subject, scope.Scope);
        if (payload == null) return null;
        switch (scope.Scope)
        {
            case UserDataScopes.Exams when !UserAccessService.HasScope(key, UserDataScopes.ExamSeats):
                var examData = JsonSerializer.Deserialize<SnapshotData<ExamResponse>>(payload, Json)!;
                return examData with { Data = WithoutSeats(examData.Data) };
            // 培养方案完成情况里带有逐门课程的成绩，没有成绩权限时去掉。
            case UserDataScopes.Progress when !UserAccessService.HasScope(key, UserDataScopes.Scores):
                var modules = JsonSerializer.Deserialize<SnapshotData<ProgramModule[]>>(payload, Json)!;
                return modules with { Data = modules.Data.Select(WithoutGrades).ToArray() };
            default:
                return JsonSerializer.Deserialize<SnapshotData<JsonElement>>(payload, Json);
        }
    }

    public async Task<byte[]?> ReadCalendarAsync(string subject, string? cookie = null)
    {
        if (!string.IsNullOrEmpty(cookie))
        {
            try
            {
                var student = UserAccessService.StudentIdsOf(subject);
                if (!string.IsNullOrWhiteSpace(student))
                {
                    var coursesTask = courses.GetCoursesAsync(student, cookie);
                    var examsTask = exams.GetConfirmedExamArrangementsAsync(cookie, student);
                    await Task.WhenAll(coursesTask, examsTask);
                    var live = calendar.Render(await coursesTask, WithoutSeats(await examsTask), null);
                    await keys.SaveSnapshot(subject, UserDataScopes.Calendar, Snapshot(live), SnapshotLifetime);
                    return live;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning("实时生成日历失败，回退到已保存数据 ({Error})", ex.GetType().Name);
            }
        }
        var payload = await keys.ReadSnapshot(subject, UserDataScopes.Calendar);
        return payload == null ? null : JsonSerializer.Deserialize<SnapshotData<byte[]>>(payload, Json)!.Data;
    }

    private static ProgramModule WithoutGrades(ProgramModule module)
    {
        static ModuleCourse[] Clean(ModuleCourse[] list) => list.Select(c => c with { Grade = null, Gp = null }).ToArray();
        return module with
        {
            Children = module.Children.Select(WithoutGrades).ToArray(),
            Courses = Clean(module.Courses),
            OuterCourses = Clean(module.OuterCourses)
        };
    }
}
