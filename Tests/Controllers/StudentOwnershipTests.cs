using System.Net;
using System.Reflection;
using System.Text.Json;
using EduApi.Data.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using XAUAT.EduApi.Configuration;
using XAUAT.EduApi.Controllers.V1;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Filters;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Services;

namespace XAUAT.EduApi.Tests.Controllers;

/// <summary>
/// 用真实的路由、过滤器和缓存确认：知道别人的学籍 ID 不足以读到他的数据。
/// 数据服务用替身，只要被调用就说明越权请求已经越过了关卡。
/// </summary>
public sealed class StudentOwnershipTests : IAsyncLifetime
{
    private const string Mine = "111";
    private const string Minor = "222";
    private const string Other = "999";
    private readonly Mock<ICookieCodeService> _identity = new();
    private readonly Mock<ICourseService> _courses = new();
    private readonly Mock<IGraduateCourseService> _graduate = new();
    private readonly Mock<IExamService> _exams = new();
    private readonly Mock<IScoreService> _scores = new();
    private readonly Mock<IProgramService> _programs = new();
    private readonly Mock<ILessonSearchService> _lessons = new();
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddControllers().AddApplicationPart(typeof(ScoreController).Assembly);
        builder.Services.AddAllServices(new ServiceConfiguration
        {
            PaymentApiBaseUrl = "http://unused:8080",
            SqlConnectionString = "",
            TestAccount = new TestAccountOptions { Enabled = true, StudentId = "555", CookieMarker = "test-marker" }
        });
        foreach (var hosted in builder.Services.Where(d => d.ServiceType == typeof(IHostedService) &&
                     d.ImplementationType?.Assembly == typeof(ScoreController).Assembly).ToList()) builder.Services.Remove(hosted);
        foreach (var fake in new[]
                 {
                     ServiceDescriptor.Singleton(_identity.Object), ServiceDescriptor.Singleton(_courses.Object),
                     ServiceDescriptor.Singleton(_graduate.Object), ServiceDescriptor.Singleton(_exams.Object),
                     ServiceDescriptor.Singleton(_scores.Object), ServiceDescriptor.Singleton(_programs.Object),
                     ServiceDescriptor.Singleton(_lessons.Object)
                 }) builder.Services.Replace(fake);
        _app = builder.Build();
        _app.UseErrorHandling().UseRateLimiter();
        _app.MapControllers();
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()), Timeout = TimeSpan.FromSeconds(20) };

        _identity.Setup(x => x.ResolveCode(It.IsAny<string>(), It.IsAny<bool>())).ReturnsAsync("");
        _courses.Setup(x => x.GetCoursesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync([]);
        _graduate.Setup(x => x.GetCoursesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _exams.Setup(x => x.GetExamArrangementsAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>?>())).ReturnsAsync(new ExamResponse());
        _scores.Setup(x => x.GetScoresAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync([]);
        _scores.Setup(x => x.ParseSemesterAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(new SemesterResult());
        _programs.Setup(x => x.GetAllTrainProgram(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync([]);
        _programs.Setup(x => x.GetAllTrainPrograms(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync([]);
        _lessons.Setup(x => x.GetLessonsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
    }

    /// <summary>身份缓存可能写入本机共用的存储，会话名带随机数以免互相影响。</summary>
    private static string Session() => $"__pstsid__=x; SESSION={Guid.NewGuid():N}";

    private string SignIn(string studentIds)
    {
        var cookie = Session();
        _identity.Setup(x => x.ResolveCode(cookie, It.IsAny<bool>())).ReturnsAsync(studentIds);
        return cookie;
    }

    private async Task<(HttpStatusCode Status, string Body)> Get(string path, string? cookie, string? mode = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Content = new StringContent("", System.Text.Encoding.UTF8, "application/json");
        if (cookie != null) request.Headers.TryAddWithoutValidation("xauat", cookie);
        if (mode != null) request.Headers.Add("x-loginMode", mode);
        using var response = await _http.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private int DataCalls() => new Mock[] { _courses, _graduate, _exams, _scores, _programs, _lessons }.Sum(m => m.Invocations.Count);

    public static TheoryData<string> Endpoints => new()
    {
        "/v1/score?semester=1&studentId=", "/v1/score/Semester?studentId=", "/v1/course?studentId=", "/v1/exam?studentId=",
        "/v1/program?id=", "/v1/program/GetDic?id=", "/v1/lesson-search?studentId=",
        "/Score?semester=1&studentId=", "/Score/Semester?studentId=", "/Course?studentId=", "/Exam?studentId=",
        "/Program?id=", "/Program/GetDic?id="
    };

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task Should_serve_only_enrollments_of_the_signed_in_student(string endpoint)
    {
        var cookie = SignIn($"{Mine},{Minor}");

        Assert.Equal(HttpStatusCode.OK, (await Get(endpoint + Mine, cookie)).Status);
        Assert.Equal(1, DataCalls());
        foreach (var requested in new[] { Other, $"{Mine},{Other}", $"{Mine},", ",", "11", "1111", "555,999" })
        {
            var (status, body) = await Get(endpoint + requested, cookie);
            Assert.True(status == HttpStatusCode.Forbidden, $"{requested}: {status} {body}");
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(endpoint + Other, null)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(endpoint + Other, Session())).Status);
        Assert.Equal(1, DataCalls());
    }

    [Fact]
    public async Task Should_accept_any_order_and_check_the_school_once()
    {
        var cookie = SignIn($"{Mine},{Minor}");
        foreach (var requested in new[] { $"{Mine},{Minor}", $"{Minor},{Mine}", Minor, $"{Mine},%20{Minor}" })
            Assert.Equal(HttpStatusCode.OK, (await Get("/v1/score?semester=1&studentId=" + requested, cookie)).Status);
        _identity.Verify(x => x.ResolveCode(cookie, It.IsAny<bool>()), Times.Once);
    }

    [Fact]
    public async Task Should_recognise_an_enrollment_added_during_the_session()
    {
        var cookie = SignIn(Mine);
        await Get("/v1/exam?studentId=" + Mine, cookie);
        _identity.Setup(x => x.ResolveCode(cookie, true)).ReturnsAsync($"{Mine},{Minor}");

        Assert.Equal(HttpStatusCode.OK, (await Get("/v1/exam?studentId=" + Minor, cookie)).Status);
    }

    [Fact]
    public async Task Should_fail_closed_when_ownership_cannot_be_checked()
    {
        var down = Session();
        _identity.Setup(x => x.ResolveCode(down, It.IsAny<bool>())).ThrowsAsync(new HttpRequestException("down"));
        var expired = Session();
        _identity.Setup(x => x.ResolveCode(expired, It.IsAny<bool>())).ThrowsAsync(new UnAuthenticationError());
        var limited = Session();
        _identity.Setup(x => x.ResolveCode(limited, It.IsAny<bool>())).ThrowsAsync(new RateLimitException());

        Assert.Equal(HttpStatusCode.BadGateway, (await Get("/v1/score?semester=1&studentId=" + Mine, down)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/v1/score?semester=1&studentId=" + Mine, expired)).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Get("/v1/score?semester=1&studentId=" + Mine, limited)).Status);
        Assert.Equal(0, DataCalls());
    }

    [Fact]
    public async Task Should_not_let_the_graduate_mode_bypass_undergraduate_checks()
    {
        var cookie = SignIn(Mine);

        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/v1/score?semester=1&studentId=" + Other, cookie, "1")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/v1/course?studentId=" + Other, cookie, "0")).Status);
        Assert.Equal(0, DataCalls());
        // 研究生课表由会话决定，学号只是登录名，不在本科教务里核实。
        Assert.Equal(HttpStatusCode.OK, (await Get("/v1/course?studentId=20240001", Session(), "1")).Status);
        _graduate.Verify(x => x.GetCoursesAsync("20240001", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Should_keep_test_account_working_without_asking_the_school()
    {
        Assert.Equal(HttpStatusCode.OK, (await Get("/v1/score?semester=1&studentId=555", "__pstsid__=test-marker; SESSION=test-marker;")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Get("/v1/program?id=555", null)).Status);
        _identity.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Should_keep_error_formats_of_both_api_versions()
    {
        var cookie = SignIn(Mine);

        var v1 = JsonSerializer.Deserialize<JsonElement>((await Get("/v1/score?semester=1&studentId=" + Other, cookie)).Body);
        Assert.Equal(ApiCodes.AuthFailed, v1.GetProperty("code").GetInt32());
        Assert.NotEqual("", v1.GetProperty("message").GetString());
        var course = JsonSerializer.Deserialize<JsonElement>((await Get("/Course?studentId=" + Other, cookie)).Body);
        Assert.False(course.GetProperty("success").GetBoolean());
        Assert.Equal(JsonValueKind.String, JsonSerializer.Deserialize<JsonElement>((await Get("/Exam?studentId=" + Other, cookie)).Body).ValueKind);
    }

    /// <summary>新增接口忘记挂过滤器时，这里会失败。</summary>
    [Fact]
    public void Should_guard_every_action_that_takes_a_student_id()
    {
        var actions = typeof(ScoreController).Assembly.GetTypes().Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.GetParameters().Any(p => p.Name == "studentId" || (p.Name == "id" && m.DeclaringType!.Name == "ProgramController")))
            .ToList();

        Assert.Equal(13, actions.Count);
        Assert.All(actions, m => Assert.Contains(
            m.GetCustomAttributes<ServiceFilterAttribute>().Concat(m.DeclaringType!.GetCustomAttributes<ServiceFilterAttribute>()),
            f => f.ServiceType == typeof(EduCrawlerRateLimitFilter)));
    }
}
