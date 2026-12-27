using System.Net;
using EduApi.Data.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using XAUAT.EduApi.Caching;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Repos;
using XAUAT.EduApi.Services;

namespace XAUAT.EduApi.Tests.Services;

/// <summary>共享数据只能发布上游确认过的结果：失败必须报错，不能变成「没有数据」。</summary>
public class ConfirmedDataTests
{
    private const string Page = "<html>学生成绩<option value=\"400\">2026-2027-1</option><option value=\"300\">2025-2026-1</option></html>";
    private readonly Mock<ICacheService> _cache = new();
    private readonly Mock<IScoreRepository> _stored = new();
    private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _answers = [];
    private readonly List<string> _requests = [];

    public ConfirmedDataTests()
    {
        _cache.Setup(m => m.GetOrCreateAsync(It.IsAny<string>(), It.IsAny<Func<Task<SemesterResult>>>(), It.IsAny<TimeSpan?>(),
                It.IsAny<CacheLevel>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .Returns((string _, Func<Task<SemesterResult>> create, TimeSpan? _, CacheLevel _, int _, CancellationToken _, bool _) => create());
        _stored.Setup(m => m.GetByUserIdAsync(It.IsAny<string>())).ReturnsAsync([]);
        _answers["semester-index"] = (HttpStatusCode.OK, Page);
    }

    private sealed class Handler(ConfirmedDataTests owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            owner._requests.Add(url);
            var (status, body) = owner._answers.First(a => url.Contains(a.Key)).Value;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private IHttpClientFactory Http()
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new Handler(this)));
        return factory.Object;
    }

    private ScoreService Scores()
    {
        var exams = new Mock<IExamService>();
        exams.Setup(e => e.GetThisSemester(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(new SemesterItem { Value = "400", Text = "2026-2027-1" });
        return new ScoreService(Http(), NullLogger<ScoreService>.Instance, exams.Object, _cache.Object, _stored.Object);
    }

    private static string Grades(string semester, string name) => $$$"""
        {"semesterId2studentGrades":{"{{{semester}}}":[{"course":{"nameZh":"{{{name}}}","credits":3},"lessonCode":"A1","lessonNameZh":"{{{name}}}","gaGrade":"95","gp":4.5,"gradeDetail":"<span>期末:95</span>"}]}}
        """;

    private static DateTime Later => DateTime.UtcNow.AddMinutes(1);

    [Fact]
    public async Task Should_list_semesters_with_scores_and_mark_minor_enrollment()
    {
        _answers["info/1?semester=400"] = (HttpStatusCode.OK, Grades("400", "高等数学"));
        _answers["info/2?semester=400"] = (HttpStatusCode.OK, Grades("400", "金融学"));
        // 学校明确返回这个学期没有成绩。
        _answers["semester=300"] = (HttpStatusCode.OK, """{"semesterId2studentGrades":{}}""");

        var semester = Assert.Single(await Scores().GetConfirmedScoresAsync("1,2", "c", Later));

        Assert.Equal("2026-2027-1", semester.Semester);
        Assert.Equal([("高等数学", false), ("金融学", true)], semester.Scores.Select(s => (s.Name, s.IsMinor)));
        _cache.Verify(m => m.SetAsync(CacheKeys.Scores("1,2", "400"), It.IsAny<List<ScoreResponse>>(), It.IsAny<TimeSpan?>(),
            It.IsAny<CacheLevel>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "", typeof(HttpRequestException))]
    [InlineData(HttpStatusCode.TooManyRequests, "", typeof(RateLimitException))]
    [InlineData(HttpStatusCode.OK, "<html>维护中</html>", typeof(InvalidDataException))]
    [InlineData(HttpStatusCode.OK, "<html>登入页面</html>", typeof(UnAuthenticationError))]
    [InlineData(HttpStatusCode.OK, "not json", typeof(InvalidDataException))]
    [InlineData(HttpStatusCode.OK, "{}", typeof(InvalidDataException))]
    public async Task Should_fail_instead_of_reporting_no_scores(HttpStatusCode status, string body, Type expected)
    {
        _answers["info/1?semester="] = (status, body);

        await Assert.ThrowsAsync(expected, () => Scores().GetConfirmedScoresAsync("1", "c", Later));
    }

    [Fact]
    public async Task Should_fail_when_semesters_are_unknown_or_time_is_up()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => Scores().GetConfirmedScoresAsync("1", "c", DateTime.UtcNow.AddSeconds(-1)));
        Assert.Single(_requests);
        _answers["semester-index"] = (HttpStatusCode.OK, "<html>其他页面</html>");
        await Assert.ThrowsAsync<InvalidDataException>(() => Scores().GetConfirmedScoresAsync("1", "c", Later));
    }

    [Fact]
    public async Task Should_reuse_cached_scores_but_not_trust_a_cached_empty_list()
    {
        _cache.Setup(m => m.GetAsync<List<ScoreResponse>>(CacheKeys.Scores("1", "400"), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ScoreResponse { Name = "缓存" }]);
        _cache.Setup(m => m.GetAsync<List<ScoreResponse>>(CacheKeys.Scores("1", "300"), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _answers["semester=300"] = (HttpStatusCode.OK, Grades("300", "大学英语"));

        var result = await Scores().GetConfirmedScoresAsync("1", "c", Later);

        Assert.Equal(["缓存", "大学英语"], result.SelectMany(s => s.Scores).Select(s => s.Name));
        Assert.DoesNotContain(_requests, r => r.Contains("semester=400"));
    }

    [Fact]
    public async Task Should_fail_instead_of_reporting_an_empty_program()
    {
        var service = new ProgramService(Http(), _cache.Object);
        _answers["root-module-json"] = (HttpStatusCode.BadGateway, "");
        await Assert.ThrowsAsync<HttpRequestException>(() => service.GetConfirmedTrainProgramAsync("c", "1"));
        Assert.Single(_requests);
        _answers["root-module-json"] = (HttpStatusCode.OK, "{}");
        await Assert.ThrowsAsync<InvalidDataException>(() => service.GetConfirmedTrainProgramAsync("c", "1"));
        _answers["root-module-json"] = (HttpStatusCode.OK, """{"children":[{"planCourses":[{"readableTerms":["1"],"course":{"nameZh":"线性代数","credits":3}}]}]}""");
        Assert.Equal("线性代数", Assert.Single(await service.GetConfirmedTrainProgramAsync("c", "1")).Name);
    }

    /// <summary>缓存改为真实读写，检查普通查询与同步之间的复用。</summary>
    private Dictionary<string, object?> UseWorkingCache()
    {
        var store = new Dictionary<string, object?>();
        _cache.Setup(m => m.SetAsync(It.IsAny<string>(), It.IsAny<It.IsAnyType>(), It.IsAny<TimeSpan?>(), It.IsAny<CacheLevel>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(new InvocationFunc(call => { store[(string)call.Arguments[0]] = call.Arguments[1]; return Task.FromResult(true); }));
        _cache.Setup(m => m.GetAsync<CompletionPlan[]>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken _) => store.GetValueOrDefault(key) as CompletionPlan[]);
        _cache.Setup(m => m.GetAsync<ProgramModule>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken _) => store.GetValueOrDefault(key) as ProgramModule);
        return store;
    }

    private static string Detail(string id, string type) =>
        $"<script>var model = {{'student':{{'id':{id},'cultivateType':{{'nameZh':'{type}'}}}},'requireInfo':{{'credits':1}},'moduleList':[]}};</script>";

    [Fact]
    public async Task Should_reuse_progress_fetched_by_normal_queries_only_for_sync()
    {
        UseWorkingCache();
        var service = new ProgramService(Http(), _cache.Object);
        _answers["info/1"] = (HttpStatusCode.OK, Detail("1", "主修"));
        _answers["info/2"] = (HttpStatusCode.OK, Detail("2", "辅修"));
        _answers["program-completion-preview"] = (HttpStatusCode.OK, """
            <div class="student-panel-body"><dl><dt>培养类型</dt><dd>主修</dd></dl><button value="1"></button></div>
            <div class="student-panel-body"><dl><dt>培养类型</dt><dd>辅修</dd></dl><button value="2"></button></div>
            """);

        // 普通查询只看主修，带有 Cookie 摘要形式的身份，学籍顺序也可能不同。
        await service.GetModules("c", ["cookie:abc", "2", "1"], "主修");
        Assert.Equal(2, _requests.Count);
        Assert.Equal(["主修", "辅修"], (await service.GetModules("c", ["1", "2"], null, allowCached: true)).Select(m => m.CultivateType));
        Assert.Equal(3, _requests.Count);
        await service.GetModules("c", ["1", "2"], null, allowCached: true);
        Assert.Equal(3, _requests.Count);
        // 普通查询始终重新抓取；其他账号不会读到这份缓存。
        await service.GetModules("c", ["1", "2"], "主修");
        Assert.Equal(5, _requests.Count);
        await service.GetModules("c", ["1"], "主修", allowCached: true);
        Assert.Equal(6, _requests.Count);
    }

    [Fact]
    public async Task Should_reuse_progress_of_single_enrollment_and_never_cache_unknown_identity()
    {
        var store = UseWorkingCache();
        var service = new ProgramService(Http(), _cache.Object);
        _answers["program-completion-preview"] = (HttpStatusCode.OK, Detail("7", "主修"));

        await service.GetModules("c", ["7"], "主修");
        Assert.Equal("主修", Assert.Single(await service.GetModules("c", ["7"], null, allowCached: true)).CultivateType);
        Assert.Single(_requests);
        store.Remove(CacheKeys.Completion("7"));
        await service.GetModules("c", ["7"], null, allowCached: true);
        Assert.Equal(2, _requests.Count);

        store.Clear();
        await Assert.ThrowsAsync<InvalidDataException>(() => service.GetModules("c", ["cookie:abc"], null, allowCached: true));
        Assert.Empty(store);
    }
}
