using System.Text;
using System.Text.Json.Serialization;
using Polly;
using XAUAT.EduApi.Caching;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Interfaces;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace XAUAT.EduApi.Services;

public interface IProgramService
{
    /// <param name="identities">由教务会话核实的身份，其中的学籍 ID 用作缓存键。</param>
    /// <param name="allowCached">
    /// 是否接受一小时内的缓存。普通查询总是重新抓取并更新缓存，共享数据同步直接复用，不再请求学校。
    /// </param>
    Task<ProgramModule[]> GetModules(string cookie, IReadOnlyCollection<string> identities, string? type, bool allowCached = false);

    public Task<List<PlanCourse>> GetAllTrainProgram(string cookie, string id, string language = "zh");

    /// <summary>只返回上游确认过的培养方案课程；上游失败或没有识别到课程时抛异常，不重试。</summary>
    Task<List<PlanCourse>> GetConfirmedTrainProgramAsync(string cookie, string id);

    public Task<Dictionary<string, List<PlanCourse>>> GetAllTrainPrograms(string cookie, string id, string language = "zh");
}

/// <summary>账号下的一个培养方案；单学籍账号没有类型信息时 <c>Type</c> 为空。</summary>
public sealed record CompletionPlan(string StudentId, string? Type);

public class ProgramService(
    IHttpClientFactory httpClientFactory,
    ICacheService cacheService,
    ILogger<ProgramService>? logger = null,
    ITestAccountResolver? testAccountResolver = null,
    ITestDataProvider? testDataProvider = null,
    IStudentRateLimitExecutor? rateLimitExecutor = null)
    : IProgramService
{
    private const string BaseUrl = "https://swjw.xauat.edu.cn";
    private static readonly TimeSpan CompletionLifetime = TimeSpan.FromHours(1);
    private readonly ILogger<ProgramService>? _logger = logger;
    private readonly IStudentRateLimitExecutor _rateLimitExecutor =
        rateLimitExecutor ?? NoOpStudentRateLimitExecutor.Instance;

    public async Task<List<PlanCourse>> GetAllTrainProgram(string cookie, string id, string language = "zh")
    {
        var ids = id.Split(",");
        var tasks = ids.Select(item => GetAllTrainProgramByOneId(cookie, item, language));
        var results = await Task.WhenAll(tasks);

        return results.SelectMany(x => x).ToList();
    }

    public async Task<List<PlanCourse>> GetConfirmedTrainProgramAsync(string cookie, string id)
    {
        if (testAccountResolver?.IsTestAccount(cookie: cookie, studentId: id) == true)
            return await testDataProvider!.GetProgramAsync();

        var courses = new List<PlanCourse>();
        foreach (var studentId in id.Split(','))
        {
            // 普通查询会把抓取失败缓存成空列表，所以只信任非空的缓存。
            var key = CacheKeys.TrainProgram(studentId);
            var program = await cacheService.GetAsync<List<PlanCourse>>(key);
            if (program is not { Count: > 0 })
            {
                program = await _rateLimitExecutor.ExecuteAsync([studentId], () => FetchTrainProgram(cookie, studentId, strict: true));
                if (program.Count == 0) throw new InvalidDataException("培养方案中没有可识别的课程");
                await cacheService.SetAsync(key, program, TimeSpan.FromDays(1));
            }
            courses.AddRange(program);
        }
        return courses;
    }

    private async Task<List<PlanCourse>> FetchTrainProgram(string cookie, string id, bool strict)
    {
        using var request =
            new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/student/for-std/program/root-module-json/{id}")
                .WithCookie(cookie);

        using var httpClient = httpClientFactory.CreateClient();
        httpClient.Timeout = TimeSpan.FromSeconds(5);

        using var response = await httpClient.SendAsync(request);
        response.ThrowIfRateLimited();
        if (strict) response.EnsureSuccessStatusCode();
        else if (!response.IsSuccessStatusCode) return [];
        var content = await response.Content.ReadAsStringAsync();

        content.ThrowIfAuthOrRateLimited();

        return GetPlanCourses(JsonSerializer.Deserialize<ProgramModel>(content) ?? new ProgramModel());
    }

    private async Task<List<PlanCourse>> GetAllTrainProgramByOneId(string cookie, string id, string language)
    {
        if (testAccountResolver?.IsTestAccount(cookie: cookie, studentId: id) == true)
        {
            _logger?.LogInformation("测试账号命中培养方案测试数据，studentId: {StudentId}", id);
            return await testDataProvider!.GetProgramAsync();
        }

        return await cacheService.GetOrCreateAsync(
            CacheKeys.TrainProgram(id),
            async () =>
            {
                var retryPolicy = Policy
                    .Handle<HttpRequestException>()
                    .Or<TaskCanceledException>()
                    .WaitAndRetryAsync(3, retryAttempt => TimeSpan.FromSeconds(6 * Math.Pow(2, retryAttempt - 1)));

                return await _rateLimitExecutor.ExecuteAsync([id], () =>
                    retryPolicy.ExecuteAsync(() => FetchTrainProgram(cookie, id, strict: false)));
            },
            TimeSpan.FromDays(1));
    }

    public async Task<ProgramModule[]> GetModules(string cookie, IReadOnlyCollection<string> identities, string? type,
        bool allowCached = false)
    {
        if (string.IsNullOrWhiteSpace(cookie)) throw new UnAuthenticationError();
        if (testAccountResolver?.IsTestAccount(cookie: cookie) == true) return [];

        const string indexUrl = $"{BaseUrl}/student/for-std/program-completion-preview";
        using var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(10);

        async Task<(string Html, Uri? Url)> Fetch(string url)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url).WithCookie(cookie);
            using var response = await client.SendAsync(request);
            response.ThrowIfRateLimited();
            var html = await response.Content.ReadAsStringAsync();
            html.ThrowIfAuthOrRateLimited();
            response.EnsureSuccessStatusCode();
            return (html, response.RequestMessage?.RequestUri);
        }

        var studentIds = identities.Where(x => x.Length > 0 && x.All(char.IsAsciiDigit)).ToArray();
        type = type?.Trim();
        bool Matches(string? value) => string.IsNullOrEmpty(type) || value == type;

        // 身份没有解析出来时不读写缓存。
        async Task<T?> Cached<T>(string key) where T : class
            => allowCached && studentIds.Length > 0 ? await cacheService.GetAsync<T>(key) : null;
        async Task Store<T>(string key, T value)
        {
            if (studentIds.Length > 0) await cacheService.SetAsync(key, value, CompletionLifetime);
        }

        var plans = await Cached<CompletionPlan[]>(CacheKeys.CompletionPlans(studentIds));
        // 单学籍账号的概览页就是详情页，对应的缓存可能单独过期。
        if (plans is [{ Type: null }] && await Cached<ProgramModule>(CacheKeys.Completion(plans[0].StudentId)) == null) plans = null;
        if (plans == null)
        {
            var index = await _rateLimitExecutor.ExecuteAsync(identities, () => Fetch(indexUrl));
            plans = ProgramCompletionParser.ReadPlans(index.Html).Distinct()
                .Select(plan => new CompletionPlan(plan.StudentId, plan.Type)).ToArray();

            // 单学籍账号可能直接重定向到详情页。
            if (plans.Length == 0)
            {
                var id = index.Url?.Segments.LastOrDefault()?.Trim('/');
                if (string.IsNullOrEmpty(id) || !id.All(char.IsAsciiDigit)) id = studentIds.SingleOrDefault();
                if (id == null) throw new InvalidDataException("Missing program enrollment");
                var root = ProgramCompletionParser.Parse(index.Html, id);
                await Store(CacheKeys.Completion(id), root);
                await Store<CompletionPlan[]>(CacheKeys.CompletionPlans(studentIds), [new CompletionPlan(id, null)]);
                return Single(root);
            }
            await Store(CacheKeys.CompletionPlans(studentIds), plans);
        }
        else if (plans is [{ Type: null }])
        {
            var root = await Cached<ProgramModule>(CacheKeys.Completion(plans[0].StudentId));
            if (root != null) return Single(root);
        }

        ProgramModule[] Single(ProgramModule root)
            => Matches(root.CultivateType) || string.IsNullOrEmpty(root.CultivateType) ? [root] : [];

        var results = new List<ProgramModule>();
        foreach (var plan in plans.Where(plan => Matches(plan.Type)))
        {
            var key = CacheKeys.Completion(plan.StudentId);
            var module = await Cached<ProgramModule>(key);
            if (module == null)
            {
                var detail = await _rateLimitExecutor.ExecuteAsync([plan.StudentId], () => Fetch($"{indexUrl}/info/{plan.StudentId}"));
                var root = ProgramCompletionParser.Parse(detail.Html, plan.StudentId);
                if (!string.IsNullOrWhiteSpace(root.CultivateType) && root.CultivateType != plan.Type)
                    throw new InvalidDataException("Unexpected program type");
                module = root with { CultivateType = plan.Type };
                await Store(key, module);
            }
            results.Add(module);
        }
        return results.ToArray();
    }

    private static List<PlanCourse> GetPlanCourses(ProgramModel result)
    {
        var list = new List<PlanCourse>();

        foreach (var item in result.Children)
        {
            list.AddRange(item.PlanCourses.Select(x => x.To()));
            list.AddRange(GetPlanCourses(item));
        }

        return list;
    }

    public async Task<Dictionary<string, List<PlanCourse>>> GetAllTrainPrograms(string cookie, string id, string language = "zh")
    {
        var result = await GetAllTrainProgram(cookie, id, language);

        return result.GroupBy(x => x.TermStr.Contains(',') ? "特殊分组" : x.TermStr)
            .OrderBy(x => x.Key)
            .ToDictionary(x => x.Key, x => x.ToList());
    }
}

public class ProgramModel
{
    [JsonPropertyName("children")] public List<ProgramModel> Children { get; init; } = [];
    [JsonPropertyName("planCourses")] public List<PlanCourses> PlanCourses { get; init; } = [];
}

[Serializable]
public class PlanCourses
{
    [JsonPropertyName("readableTerms")] public string[] ReadableTerms { get; set; } = [];
    [JsonPropertyName("course")] public CourseItem Course { get; set; } = new();

    public PlanCourse To()
    {
        var termStr = new StringBuilder();
        var termList = ReadableTerms;
        for (var index = 0; index < termList.Length; index++)
        {
            termStr.Append(termList[index]);
            if (index != termList.Length - 1)
            {
                termStr.Append(',');
            }

            if (index != 0 && index % 3 == 0)
            {
                termStr.Append('\n');
            }
        }

        return new PlanCourse()
        {
            Name = Course.NameZh,
            LessonType = Course.LessonType,
            ExamMode = Course.DefaultExamMode.Name,
            CourseTypeName = Course.CourseType.Name,
            Credits = Course.Credits,
            TermStr = termStr.ToString()
        };
    }
}

[Serializable]
public class CourseItem
{
    [JsonPropertyName("nameZh")] public string NameZh { get; set; } = "";
    [JsonPropertyName("lessonType")] public string LessonType { get; set; } = "";
    [JsonPropertyName("defaultExamMode")] public DefaultExamMode DefaultExamMode { get; set; } = new();

    [JsonPropertyName("courseType")] public CourseType CourseType { get; set; } = new();
    [JsonPropertyName("credits")] public double Credits { get; set; }
}

[Serializable]
public class DefaultExamMode
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

[Serializable]
public class CourseType
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

[Serializable]
public class PlanCourse
{
    public string Name { get; init; } = "";
    public string LessonType { get; set; } = "";
    public string ExamMode { get; set; } = "";
    public string CourseTypeName { get; set; } = "";
    public double Credits { get; set; }
    public string TermStr { get; init; } = "";
}
