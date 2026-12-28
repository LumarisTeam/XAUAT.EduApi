using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using EduApi.Data;
using EduApi.Data.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using XAUAT.EduApi.Configuration;
using XAUAT.EduApi.Controllers.V1;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Services;
using XAUAT.EduApi.Tests.TestSupport;

namespace XAUAT.EduApi.Tests.Controllers;

/// <summary>
/// 用真实的路由、限流、模型绑定和 SQLite 走一遍用户密钥接口，只替换访问学校的服务。
/// 不经过 <c>Program.cs</c>，因此不会读取 <c>.env</c>。
/// </summary>
public sealed class UserKeysApiTests : IAsyncLifetime
{
    private const string ServiceToken = "test-service-credential-0123456789";
    private const string TestMarker = "unit-test-marker";
    private readonly Mock<ICookieCodeService> _identity = new();
    private readonly Mock<ICourseService> _courses = new();
    private readonly Mock<IExamService> _exams = new();
    private readonly Mock<IScoreService> _scores = new();
    private readonly Mock<IProgramService> _programs = new();
    private SqliteContextFactory _factory = null!;
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        _factory = await SqliteContextFactory.CreateAsync();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddControllers().AddApplicationPart(typeof(UserKeysController).Assembly);
        builder.Services.AddAllServices(new ServiceConfiguration
        {
            PaymentApiBaseUrl = "http://xauat-paymentapi:8080",
            SqlConnectionString = "",
            LuminousInternalToken = ServiceToken,
            UserKeysDataProtectionPath = _factory.Folder("ring"),
            TestAccount = new TestAccountOptions { Enabled = true, StudentId = "111", CookieMarker = TestMarker }
        });
        var background = builder.Services.Where(d => d.ServiceType == typeof(IHostedService) &&
            d.ImplementationType?.Assembly == typeof(UserKeysController).Assembly).ToList();
        foreach (var descriptor in background) builder.Services.Remove(descriptor);
        builder.Services.Replace(ServiceDescriptor.Singleton<IDbContextFactory<EduContext>>(_factory));
        builder.Services.Replace(ServiceDescriptor.Singleton(_identity.Object));
        builder.Services.Replace(ServiceDescriptor.Singleton(_courses.Object));
        builder.Services.Replace(ServiceDescriptor.Singleton(_exams.Object));
        builder.Services.Replace(ServiceDescriptor.Singleton(_scores.Object));
        builder.Services.Replace(ServiceDescriptor.Singleton(_programs.Object));
        _app = builder.Build();
        _app.UseErrorHandling().UseRateLimiter();
        _app.MapControllers();
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()), Timeout = TimeSpan.FromSeconds(20) };

        _courses.Setup(x => x.GetCoursesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync([new CourseActivity { CourseName = "高等数学" }]);
        SetExams(new ExamInfo { Name = "测试", Time = "2026-06-22 14:00-16:00", Location = "教学楼B202", Seat = "12" });
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        _factory.Dispose();
    }

    private void SetExams(params ExamInfo[] exams)
        => _exams.Setup(x => x.GetConfirmedExamArrangementsAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(() => new ExamResponse { Exams = [.. exams], CanClick = exams.Length > 0 });

    private void SetIdentity(string cookie, string student)
        => _identity.Setup(x => x.ResolveCode(cookie, It.IsAny<bool>())).ReturnsAsync(student);

    private async Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Response)> Send(
        HttpMethod method, string path, object? body = null, string? bearer = null, string? service = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = JsonContent.Create(body);
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (service != null) request.Headers.Add("X-Luminous-Service", service);
        var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var json = response.Content.Headers.ContentType?.MediaType == "application/json" && text.Length > 0
            ? JsonSerializer.Deserialize<JsonElement>(text) : default;
        return (response.StatusCode, json, response);
    }

    private async Task<string> OpenSession(string cookie, string student)
    {
        SetIdentity(cookie, student);
        var (status, body, _) = await Send(HttpMethod.Post, "/v1/me/keys/session", new { cookie });
        Assert.Equal(HttpStatusCode.OK, status);
        return body.GetProperty("token").GetString()!;
    }

    private async Task<JsonElement> Sync(string session, string cookie, params string[] scopes)
    {
        var (status, body, _) = await Send(HttpMethod.Post, "/v1/me/sync", new { cookie, scopes = scopes.Length == 0 ? null : scopes }, session);
        Assert.Equal(HttpStatusCode.OK, status);
        return body.GetProperty("scopes");
    }

    private async Task<(string Id, string Token)> CreateKey(string session, params string[] scopes)
    {
        var (status, body, _) = await Send(HttpMethod.Post, "/v1/me/keys", NewKey(scopes), session);
        Assert.Equal(HttpStatusCode.OK, status);
        return (body.GetProperty("key").GetProperty("id").GetString()!, body.GetProperty("token").GetString()!);
    }

    private static object NewKey(params string[] scopes)
        => new { name = "pc", purpose = "宿舍电脑", scopes, expiresInDays = 90, operationId = Guid.NewGuid().ToString("N") };

    private async Task<string> Grant(string token)
    {
        var (status, body, _) = await Send(HttpMethod.Post, "/v1/internal/mcp/introspect", new { token }, service: ServiceToken);
        Assert.Equal(HttpStatusCode.OK, status);
        return body.GetProperty("grant").GetString()!;
    }

    private Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Response)> ReadData(string grant, string resource)
        => Send(HttpMethod.Get, "/v1/internal/me/" + resource, bearer: grant, service: ServiceToken);

    private static void AssertError(HttpStatusCode status, string error,
        (HttpStatusCode Status, JsonElement Body, HttpResponseMessage Response) result)
    {
        Assert.Equal(status, result.Status);
        Assert.Equal(error, result.Body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Should_share_synced_data_through_mcp_and_calendar_keys()
    {
        var session = await OpenSession("c", "111222");
        AssertError(HttpStatusCode.Conflict, "sync_required", await Send(HttpMethod.Post, "/v1/me/keys", NewKey("courses:read"), session));
        Assert.Equal(0, (await Send(HttpMethod.Get, "/v1/me/sync", bearer: session)).Body.GetProperty("scopes").GetArrayLength());
        Assert.Equal(0, (await Sync(session, "c")).GetArrayLength());

        await Sync(session, "c", "courses:read");
        // 只有课程快照，不能用来创建考试密钥。
        AssertError(HttpStatusCode.Conflict, "sync_required", await Send(HttpMethod.Post, "/v1/me/keys", NewKey("exams:read"), session));
        var mcp = await CreateKey(session, "courses:read");
        await Sync(session, "c", "calendar:read");
        var cal = await CreateKey(session, "calendar:read");

        var status = (await Send(HttpMethod.Get, "/v1/me/sync", bearer: session)).Body.GetProperty("scopes");
        Assert.Equal(["courses:read", "calendar:read"], status.EnumerateArray().Select(s => s.GetProperty("scope").GetString()));
        Assert.InRange(status[0].GetProperty("syncedAt").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow);
        Assert.InRange(status[0].GetProperty("expiresAt").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddDays(29), DateTimeOffset.UtcNow.AddDays(30));
        Assert.EndsWith("Z", status[0].GetProperty("expiresAt").GetString());

        var grant = await Grant(mcp.Token);
        Assert.Equal("高等数学", (await ReadData(grant, "courses")).Body.GetProperty("data")[0].GetProperty("courseName").GetString());
        AssertError(HttpStatusCode.Forbidden, "insufficient_scope", await ReadData(grant, "exams"));
        AssertError(HttpStatusCode.Forbidden, "insufficient_scope", await ReadData(grant, "unknown"));

        var ics = await _http.GetStringAsync("/v1/calendar/feed.ics?token=" + cal.Token);
        Assert.Contains("LOCATION:教室: 教学楼B202\r\n", ics);
        Assert.DoesNotContain("座位号", ics);
        // 两类密钥不能互换。
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync("/v1/calendar/feed.ics?token=" + mcp.Token)).StatusCode);
        AssertError(HttpStatusCode.Unauthorized, "invalid_key", await Send(HttpMethod.Post, "/v1/internal/mcp/introspect", new { token = cal.Token }, service: ServiceToken));

        var keys = await Send(HttpMethod.Get, "/v1/me/keys", bearer: session);
        Assert.Equal(2, keys.Body.GetArrayLength());
        Assert.Equal("宿舍电脑", keys.Body[0].GetProperty("purpose").GetString());
        Assert.EndsWith("Z", keys.Body[0].GetProperty("expiresAt").GetString());
    }

    [Fact]
    public async Task Should_read_live_data_without_updating_shared_data()
    {
        var session = await OpenSession("c", "111222");
        await Sync(session, "c", "courses:read");
        var key = await CreateKey(session, "courses:read");
        var grant = await Grant(key.Token);
        _courses.Setup(x => x.GetCoursesAsync("111222", "c", It.IsAny<string>()))
            .ReturnsAsync([new CourseActivity { CourseName = "实时课程" }]);

        var live = await ReadData(grant, "courses");

        Assert.Equal(HttpStatusCode.OK, live.Status);
        Assert.Equal("实时课程", live.Body.GetProperty("data")[0].GetProperty("courseName").GetString());
        await using var db = _factory.CreateDbContext();
        var snapshot = await db.UserAccessRecords.SingleAsync(k => k.Kind == "snapshot" && k.Scopes == "courses:read");
        using var payload = JsonDocument.Parse(snapshot.Payload);
        Assert.Equal("实时课程", payload.RootElement.GetProperty("data")[0].GetProperty("courseName").GetString());
    }

    [Fact]
    public async Task Should_return_only_fields_covered_by_the_selected_scopes()
    {
        var module = new ProgramModule
        {
            Name = "必修", PassedCredits = 3, OuterCourses = [Course("外")],
            Children = [new ProgramModule { Name = "数学", Courses = [Course("内")] }]
        };
        static ModuleCourse Course(string name) => new(name, null, 3, true, [], "95", "4.5", "PASSED", null, null);
        _programs.Setup(x => x.GetModules(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), null, It.IsAny<bool>())).ReturnsAsync([module]);
        _programs.Setup(x => x.GetConfirmedTrainProgramAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync([new PlanCourse { Name = "线性代数" }]);
        _scores.Setup(x => x.GetConfirmedScoresAsync("111222", "c", It.IsAny<DateTime>()))
            .ReturnsAsync([new SemesterScores("2026-2027-1", [new ScoreResponse { Name = "高等数学", Grade = "95", UserId = "111222" }])]);
        var session = await OpenSession("c", "111222");
        await Sync(session, "c", "exams:read", "exams.seat:read", "progress:read", "program:read", "scores:read");
        var narrow = await Grant((await CreateKey(session, "exams:read", "progress:read")).Token);
        var wide = await Grant((await CreateKey(session, "exams:read", "exams.seat:read", "progress:read", "program:read", "scores:read")).Token);

        Assert.Equal("", (await ReadData(narrow, "exams")).Body.GetProperty("data").GetProperty("exams")[0].GetProperty("seat").GetString());
        Assert.Equal("12", (await ReadData(wide, "exams")).Body.GetProperty("data").GetProperty("exams")[0].GetProperty("seat").GetString());

        var hidden = (await ReadData(narrow, "progress")).Body.GetProperty("data")[0];
        Assert.Equal(3, hidden.GetProperty("passedCredits").GetDouble());
        Assert.DoesNotContain("95", hidden.GetRawText());
        Assert.DoesNotContain("4.5", hidden.GetRawText());
        Assert.Equal("内", hidden.GetProperty("children")[0].GetProperty("courses")[0].GetProperty("name").GetString());
        Assert.Contains("95", (await ReadData(wide, "progress")).Body.GetRawText());

        Assert.Equal("线性代数", (await ReadData(wide, "program")).Body.GetProperty("data")[0].GetProperty("name").GetString());
        var scores = (await ReadData(wide, "scores")).Body;
        Assert.Equal("2026-2027-1", scores.GetProperty("data")[0].GetProperty("semester").GetString());
        Assert.Equal("95", scores.GetProperty("data")[0].GetProperty("scores")[0].GetProperty("grade").GetString());
        Assert.DoesNotContain("111222", scores.GetRawText());
    }

    [Fact]
    public async Task Should_change_scopes_of_existing_key_without_replacing_it()
    {
        var session = await OpenSession("c", "111222");
        await Sync(session, "c", "courses:read", "exams:read");
        var key = await CreateKey(session, "courses:read", "exams:read");
        var grant = await Grant(key.Token);
        Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Response)> Patch(object body, string? bearer = null, string? id = null)
            => Send(HttpMethod.Patch, "/v1/me/keys/" + (id ?? key.Id), body, bearer ?? session);

        var narrowed = await Patch(new { scopes = new[] { "courses:read" } });
        Assert.Equal(HttpStatusCode.OK, narrowed.Status);
        Assert.Equal("pc", narrowed.Body.GetProperty("name").GetString());
        // 旧权限下签发的临时授权立即失效，不再需要的数据也已删除。
        Assert.Equal(HttpStatusCode.Unauthorized, (await ReadData(grant, "exams")).Status);
        AssertError(HttpStatusCode.Forbidden, "insufficient_scope", await ReadData(await Grant(key.Token), "exams"));
        await using (var db = _factory.CreateDbContext())
            Assert.Equal(["courses:read"], await db.UserAccessRecords.Where(k => k.Kind == "snapshot").Select(k => k.Scopes).ToListAsync());

        var widened = await Patch(new { name = " 笔记本 ", purpose = "", scopes = new[] { "exams:read", "courses:read" } });
        Assert.Equal("笔记本", widened.Body.GetProperty("name").GetString());
        Assert.Equal("", widened.Body.GetProperty("purpose").GetString());
        // 新增权限后即可实时读取，不需要先更新共享数据。
        Assert.Equal(HttpStatusCode.OK, (await ReadData(await Grant(key.Token), "exams")).Status);

        var other = await OpenSession("d", "999");
        Assert.Equal(HttpStatusCode.NotFound, (await Patch(new { name = "x" }, bearer: other)).Status);
        AssertError(HttpStatusCode.Conflict, "scope_exclusive", await Patch(new { scopes = new[] { "calendar:read" } }));
        await Sync(session, "c", "calendar:read");
        var calendar = await CreateKey(session, "calendar:read");
        AssertError(HttpStatusCode.Conflict, "scope_exclusive", await Patch(new { scopes = new[] { "courses:read" } }, id: calendar.Id));
        Assert.Equal(HttpStatusCode.OK, (await Patch(new { name = "手机" }, id: calendar.Id)).Status);

        await Send(HttpMethod.Delete, "/v1/me/keys/" + key.Id, bearer: session);
        AssertError(HttpStatusCode.Conflict, "key_inactive", await Patch(new { scopes = new[] { "exams:read" } }));
    }

    [Theory]
    [InlineData()]
    [InlineData("unknown:read")]
    [InlineData("exams.seat:read")]
    [InlineData("calendar:read", "courses:read")]
    [InlineData("courses:read exams:read")]
    public async Task Should_reject_scope_combinations_that_cannot_be_granted(params string[] scopes)
    {
        var session = await OpenSession("c", "111222");
        await Sync(session, "c", "courses:read", "exams:read");
        var key = await CreateKey(session, "courses:read");

        AssertError(HttpStatusCode.BadRequest, "invalid_request", await Send(HttpMethod.Post, "/v1/me/keys", NewKey(scopes), session));
        AssertError(HttpStatusCode.BadRequest, "invalid_request", await Send(HttpMethod.Patch, "/v1/me/keys/" + key.Id, new { scopes }, session));
        AssertError(HttpStatusCode.BadRequest, "invalid_request", await Send(HttpMethod.Post, "/v1/me/sync", new { cookie = "c", scopes }, session));
    }

    [Fact]
    public async Task Should_return_overview_with_session_only_when_requested()
    {
        var session = await OpenSession("c", "111222");
        await Sync(session, "c", "courses:read", "exams:read");
        var older = await CreateKey(session, "courses:read", "exams:read", "scores:read");
        var newer = await CreateKey(session, "courses:read");
        var other = await OpenSession("d", "999");
        await Sync(other, "d", "courses:read");
        await CreateKey(other, "courses:read");

        var plain = await Send(HttpMethod.Post, "/v1/me/keys/session", new { cookie = "c" });
        Assert.False(plain.Body.TryGetProperty("overview", out _));

        var opened = await Send(HttpMethod.Post, "/v1/me/keys/session", new { cookie = "c", overview = true });
        Assert.Equal("no-store", opened.Response.Headers.CacheControl!.ToString());
        var overview = opened.Body.GetProperty("overview");
        Assert.Equal([newer.Id, older.Id], overview.GetProperty("keys").EnumerateArray().Select(k => k.GetProperty("id").GetString()));
        Assert.DoesNotContain(newer.Token, opened.Body.GetRawText());
        Assert.DoesNotContain("protectedSecret", opened.Body.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("digest", opened.Body.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("payload", opened.Body.GetRawText(), StringComparison.OrdinalIgnoreCase);
        // 与单独的接口完全一致，客户端可以任选其一。
        async Task<string> Get(string path) => (await Send(HttpMethod.Get, path, bearer: session)).Body.GetRawText();
        Assert.Equal(await Get("/v1/me/keys"), overview.GetProperty("keys").GetRawText());
        Assert.Equal(await Get("/v1/me/sync"), overview.GetProperty("sync").GetRawText());
        Assert.Equal(await Get("/v1/me/keys/scopes"), overview.GetProperty("scopes").GetRawText());
        Assert.Equal(await Get("/v1/me/keys?overview=true"), overview.GetRawText());
        Assert.Equal(JsonValueKind.Null, overview.GetProperty("sync").GetProperty("scopes")[2].GetProperty("syncedAt").ValueKind);
    }

    [Fact]
    public async Task Should_require_a_valid_management_session_for_joined_reads()
    {
        var session = await OpenSession("c", "111222");
        await Sync(session, "c", "courses:read");
        var key = await CreateKey(session, "courses:read");
        async Task CheckRejected(string bearer)
        {
            foreach (var path in new[] { "/v1/me/keys", "/v1/me/keys?overview=true", "/v1/me/sync" })
                AssertError(HttpStatusCode.Unauthorized, "management_session_expired", await Send(HttpMethod.Get, path, bearer: bearer));
            AssertError(HttpStatusCode.Unauthorized, "management_session_expired",
                await Send(HttpMethod.Post, $"/v1/me/keys/{key.Id}/reveal", bearer: bearer));
        }

        await CheckRejected(session + "invalid");
        await using var db = _factory.CreateDbContext();
        await db.UserAccessRecords.Where(k => k.Kind == "session").ExecuteUpdateAsync(u => u.SetProperty(k => k.RevokedAt, DateTime.UtcNow));
        await CheckRejected(session);
    }

    [Fact]
    public async Task Should_keep_database_access_per_request_low()
    {
        var session = await OpenSession("c", "111222,333444");
        async Task Expect(int commands, HttpMethod method, string path, object? body = null)
        {
            _factory.Commands.Clear();
            var status = (await Send(method, path, body, session)).Status;
            Assert.True((int)status < 300, $"{method} {path}: {status}");
            Assert.True(commands == _factory.Commands.Count, $"{method} {path}: {string.Join("\n", _factory.Commands)}");
        }

        await Expect(5, HttpMethod.Post, "/v1/me/sync", new { cookie = "c", scopes = new[] { "courses:read", "exams:read" } });
        await Expect(3, HttpMethod.Post, "/v1/me/keys", NewKey("courses:read", "exams:read"));
        var key = await CreateKey(session, "courses:read", "exams:read");
        await Expect(3, HttpMethod.Post, "/v1/me/keys/session", new { cookie = "c", overview = true });
        Assert.DoesNotContain(_factory.Commands, sql => sql.StartsWith("SELECT") && sql.Contains("Payload"));
        await Expect(1, HttpMethod.Get, "/v1/me/keys");
        await Expect(1, HttpMethod.Get, "/v1/me/keys?overview=true");
        await Expect(1, HttpMethod.Get, "/v1/me/sync");
        await Expect(1, HttpMethod.Get, "/v1/me/keys/scopes");
        await Expect(1, HttpMethod.Post, $"/v1/me/keys/{key.Id}/reveal");
        await Expect(5, HttpMethod.Post, "/v1/me/sync", new { cookie = "c" });
        await Expect(3, HttpMethod.Patch, $"/v1/me/keys/{key.Id}", new { name = "笔记本" });
        await Expect(4, HttpMethod.Delete, $"/v1/me/keys/{key.Id}");
    }

    [Fact]
    public async Task Should_revoke_only_own_keys_and_keep_first_revocation_time()
    {
        var session = await OpenSession("c", "111222");
        await Sync(session, "c", "courses:read");
        var key = await CreateKey(session, "courses:read");
        var other = await OpenSession("d", "999");
        async Task<string?> RevokedAt() => (await Send(HttpMethod.Get, "/v1/me/keys", bearer: session)).Body[0].GetProperty("revokedAt").GetString();

        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, "/v1/me/keys/" + key.Id, bearer: other)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, "/v1/me/keys", bearer: other)).Status);
        Assert.Null(await RevokedAt());
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, "/v1/me/keys/" + key.Id, bearer: session)).Status);
        var first = await RevokedAt();
        Assert.NotNull(first);
        await using (var db = _factory.CreateDbContext())
            Assert.False(await db.UserAccessRecords.AnyAsync(k => k.Kind == "snapshot"));
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, "/v1/me/keys", bearer: session)).Status);
        Assert.Equal(first, await RevokedAt());
    }

    [Fact]
    public async Task Should_describe_grantable_scopes()
    {
        var session = await OpenSession("c", "111222");

        var scopes = (await Send(HttpMethod.Get, "/v1/me/keys/scopes", bearer: session)).Body.EnumerateArray()
            .ToDictionary(s => s.GetProperty("scope").GetString()!);

        Assert.True(scopes["scores:read"].GetProperty("sensitive").GetBoolean());
        Assert.True(scopes["calendar:read"].GetProperty("exclusive").GetBoolean());
        Assert.Equal("exams:read", scopes["exams.seat:read"].GetProperty("requires").GetString());
        Assert.False(scopes["courses:read"].GetProperty("sensitive").GetBoolean());
        Assert.All(scopes.Keys, a => Assert.DoesNotContain(scopes.Keys, b => a != b && b.Contains(a)));
    }

    [Fact]
    public async Task Should_update_only_requested_data_that_is_already_authorized()
    {
        var session = await OpenSession("c", "111222");
        await Sync(session, "c", "courses:read", "exams:read");
        await CreateKey(session, "courses:read", "exams:read");
        _exams.Invocations.Clear();

        var (status, body, _) = await Send(HttpMethod.Post, "/v1/me/sync", new { cookie = "c", only = new[] { "courses:read", "scores:read" } }, session);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("courses:read", Assert.Single(body.GetProperty("scopes").EnumerateArray()).GetProperty("scope").GetString());
        Assert.Empty(_exams.Invocations);
        _scores.VerifyNoOtherCalls();
        var none = await Send(HttpMethod.Post, "/v1/me/sync", new { cookie = "c", only = new[] { "scores:read" } }, session);
        Assert.Equal(HttpStatusCode.OK, none.Status);
        Assert.Equal(0, none.Body.GetProperty("scopes").GetArrayLength());
    }

    [Fact]
    public async Task Should_publish_other_data_when_one_resource_fails()
    {
        var session = await OpenSession("c", "111222");
        await Sync(session, "c", "courses:read", "exams:read");
        await CreateKey(session, "courses:read", "exams:read", "scores:read");
        async Task<Dictionary<string, string?>> Times() => (await Send(HttpMethod.Get, "/v1/me/sync", bearer: session)).Body.GetProperty("scopes")
            .EnumerateArray().ToDictionary(s => s.GetProperty("scope").GetString()!, s => s.GetProperty("syncedAt").GetString());
        var before = await Times();
        _exams.Setup(x => x.GetConfirmedExamArrangementsAsync(It.IsAny<string>(), It.IsAny<string>())).ThrowsAsync(new InvalidDataException("unknown page"));
        _scores.Setup(x => x.GetConfirmedScoresAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>())).ThrowsAsync(new RateLimitException());

        var result = (await Sync(session, "c")).EnumerateArray().ToDictionary(s => s.GetProperty("scope").GetString()!);

        Assert.Equal(JsonValueKind.Null, result["courses:read"].GetProperty("error").ValueKind);
        Assert.Equal("upstream_unavailable", result["exams:read"].GetProperty("error").GetString());
        Assert.Equal("rate_limited", result["scores:read"].GetProperty("error").GetString());
        var after = await Times();
        Assert.NotEqual(before["courses:read"], after["courses:read"]);
        Assert.Equal(before["exams:read"], after["exams:read"]);
        Assert.Null(after["scores:read"]);
    }

    [Fact]
    public async Task Should_separate_service_errors_from_invalid_user_credentials()
    {
        foreach (var service in new[] { null, "wrong" })
        {
            AssertError(HttpStatusCode.Forbidden, "service_unauthorized", await Send(HttpMethod.Post, "/v1/internal/mcp/introspect", new { token = "x" }, service: service));
            AssertError(HttpStatusCode.Forbidden, "service_unauthorized", await Send(HttpMethod.Get, "/v1/internal/me/courses", service: service));
        }
        AssertError(HttpStatusCode.Unauthorized, "invalid_key", await Send(HttpMethod.Post, "/v1/internal/mcp/introspect", new { token = "x" }, service: ServiceToken));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/v1/internal/me/courses", bearer: "x", service: ServiceToken)).Status);

        var session = await OpenSession("c", "111222");
        await Sync(session, "c", "courses:read");
        var grant = await Grant((await CreateKey(session, "courses:read")).Token);
        await using (var db = _factory.CreateDbContext())
            await db.UserAccessRecords.Where(k => k.Kind == "snapshot").ExecuteDeleteAsync();
        // 有保存的教务会话时，没有快照也可以实时读取。
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/v1/internal/me/courses", bearer: grant, service: ServiceToken)).Status);
        await using (var db = _factory.CreateDbContext())
            await db.UserAccessRecords.Where(k => k.Kind == "cookie" || k.Kind == "snapshot").ExecuteDeleteAsync();
        AssertError(HttpStatusCode.Conflict, "sync_required", await Send(HttpMethod.Get, "/v1/internal/me/courses", bearer: grant, service: ServiceToken));
    }

    [Theory]
    [InlineData("GET", "/v1/me/keys")]
    [InlineData("GET", "/v1/me/keys/scopes")]
    [InlineData("PATCH", "/v1/me/keys/x")]
    [InlineData("GET", "/v1/me/sync")]
    [InlineData("POST", "/v1/me/sync")]
    [InlineData("POST", "/v1/me/keys")]
    [InlineData("POST", "/v1/me/keys/x/reveal")]
    [InlineData("POST", "/v1/me/keys/x/restore")]
    [InlineData("DELETE", "/v1/me/keys/x")]
    [InlineData("DELETE", "/v1/me/keys")]
    public async Task Should_report_expired_management_session(string method, string path)
    {
        object? body = path switch
        {
            "/v1/me/sync" when method == "POST" => new { cookie = "c" },
            "/v1/me/keys" when method == "POST" => NewKey("courses:read"),
            "/v1/me/keys/x" when method == "PATCH" => new { name = "x" },
            "/v1/me/keys/x/restore" => new { token = "x" },
            _ => null
        };
        AssertError(HttpStatusCode.Unauthorized, "management_session_expired", await Send(new HttpMethod(method), path, body, "lum_session_x.y"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/student/login")]
    [InlineData("111,")]
    public async Task Should_report_school_session_when_identity_cannot_be_resolved(string student)
    {
        SetIdentity("c", student);
        AssertError(HttpStatusCode.Unauthorized, "school_session_expired", await Send(HttpMethod.Post, "/v1/me/keys/session", new { cookie = "c" }));
    }

    [Fact]
    public async Task Should_map_school_failures_when_session_or_sync_cannot_finish()
    {
        _identity.Setup(x => x.ResolveCode("expired", It.IsAny<bool>())).ThrowsAsync(new UnAuthenticationError());
        _identity.Setup(x => x.ResolveCode("down", It.IsAny<bool>())).ThrowsAsync(new HttpRequestException("down"));
        _identity.Setup(x => x.ResolveCode("limited", It.IsAny<bool>())).ThrowsAsync(new RateLimitException());
        AssertError(HttpStatusCode.Unauthorized, "school_session_expired", await Send(HttpMethod.Post, "/v1/me/keys/session", new { cookie = "" }));
        AssertError(HttpStatusCode.Unauthorized, "school_session_expired", await Send(HttpMethod.Post, "/v1/me/keys/session", new { cookie = "expired" }));
        AssertError(HttpStatusCode.ServiceUnavailable, "upstream_unavailable", await Send(HttpMethod.Post, "/v1/me/keys/session", new { cookie = "down" }));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(HttpMethod.Post, "/v1/me/keys/session", new { cookie = "limited" })).Status);

        var session = await OpenSession("c", "111222");
        await Sync(session, "c", "exams:read");
        await CreateKey(session, "exams:read");
        var before = (await Send(HttpMethod.Get, "/v1/me/sync", bearer: session)).Body.GetRawText();

        async Task<(HttpStatusCode, JsonElement, HttpResponseMessage)> SyncFailing(Exception failure)
        {
            _exams.Setup(x => x.GetConfirmedExamArrangementsAsync(It.IsAny<string>(), It.IsAny<string>())).ThrowsAsync(failure);
            return await Send(HttpMethod.Post, "/v1/me/sync", new { cookie = "c" }, session);
        }
        AssertError(HttpStatusCode.Unauthorized, "school_session_expired", await SyncFailing(new UnAuthenticationError()));
        AssertError(HttpStatusCode.ServiceUnavailable, "upstream_unavailable", await SyncFailing(new HttpRequestException("down")));
        AssertError(HttpStatusCode.ServiceUnavailable, "upstream_unavailable", await SyncFailing(new InvalidDataException("unknown page")));
        var limited = await SyncFailing(new RateLimitException());
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.Item1);
        Assert.NotNull(limited.Item3.Headers.RetryAfter);
        // 解析失败，且重新确认时学校已不认这个 cookie：是会话过期，不是上游故障。
        _identity.Setup(x => x.ResolveCode("c", true)).ReturnsAsync("");
        AssertError(HttpStatusCode.Unauthorized, "school_session_expired", await SyncFailing(new InvalidDataException("login page")));

        Assert.Equal(before, (await Send(HttpMethod.Get, "/v1/me/sync", bearer: session)).Body.GetRawText());
    }

    [Fact]
    public async Task Should_let_owner_manage_existing_key_after_student_record_is_added()
    {
        var first = await OpenSession("c1", "111222");
        await Sync(first, "c1", "calendar:read");
        var key = await CreateKey(first, "calendar:read");

        var second = await OpenSession("c2", "333444,111222");

        Assert.Equal(key.Id, (await Send(HttpMethod.Get, "/v1/me/keys", bearer: second)).Body[0].GetProperty("id").GetString());
        // 新会话已保存新的教务 Cookie，日历可以直接实时读取。
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/v1/calendar/feed.ics?token=" + key.Token)).StatusCode);
        AssertError(HttpStatusCode.Unauthorized, "management_session_expired", await Send(HttpMethod.Post, "/v1/me/sync", new { cookie = "c1" }, second));
        await Sync(second, "c2");
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/v1/calendar/feed.ics?token=" + key.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, "/v1/me/keys/" + key.Id, bearer: second)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync("/v1/calendar/feed.ics?token=" + key.Token)).StatusCode);
    }

    [Fact]
    public async Task Should_serve_test_account_without_contacting_school_or_touching_real_students()
    {
        var student = await OpenSession("c", "111");
        await Sync(student, "c", "calendar:read");
        await CreateKey(student, "calendar:read");
        _identity.Invocations.Clear();
        var cookie = $"__pstsid__={TestMarker}; SESSION={TestMarker};";

        var (status, body, _) = await Send(HttpMethod.Post, "/v1/me/keys/session", new { cookie });
        Assert.Equal(HttpStatusCode.OK, status);
        var session = body.GetProperty("token").GetString()!;
        await Sync(session, cookie, "calendar:read");
        await CreateKey(session, "calendar:read");

        _identity.Verify(x => x.ResolveCode(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
        Assert.Equal(1, (await Send(HttpMethod.Get, "/v1/me/keys", bearer: session)).Body.GetArrayLength());
        Assert.Equal(1, (await Send(HttpMethod.Get, "/v1/me/keys", bearer: student)).Body.GetArrayLength());
    }

    [Fact]
    public async Task Should_not_block_other_users_when_some_syncs_are_slow()
    {
        var gate = new TaskCompletionSource();
        var waiting = 0;
        _courses.Setup(x => x.GetCoursesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns(async () =>
            {
                Interlocked.Increment(ref waiting);
                await gate.Task;
                return [];
            });
        var slow = new List<Task>();
        try
        {
            for (var i = 0; i < 20; i++)
            {
                var session = await OpenSession($"c{i}", $"{1000 + i}");
                slow.Add(Sync(session, $"c{i}", "courses:read"));
            }
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref waiting) == 20, TimeSpan.FromSeconds(10)));
        }
        finally { gate.SetResult(); }
        await Task.WhenAll(slow);
    }

    [Fact]
    public async Task Should_reject_flood_without_service_credential_and_still_serve_luminous()
    {
        // 只发请求头、不发正文的连接会一直占着名额。它们占满自己的小桶，不影响 Luminous。
        var clients = new List<TcpClient>();
        try
        {
            var responses = new List<Task<string>>();
            for (var i = 0; i < 20; i++)
            {
                var client = new TcpClient();
                clients.Add(client);
                await client.ConnectAsync(IPAddress.Loopback, _http.BaseAddress!.Port);
                await client.GetStream().WriteAsync("POST /v1/internal/mcp/introspect HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\nContent-Length: 13\r\n\r\n"u8.ToArray());
                responses.Add(new StreamReader(client.GetStream()).ReadLineAsync()!);
            }

            var rejected = await (await Task.WhenAny(responses)).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains(" 429 ", rejected);
            AssertError(HttpStatusCode.Unauthorized, "invalid_key", await Send(HttpMethod.Post, "/v1/internal/mcp/introspect", new { token = "x" }, service: ServiceToken));
        }
        finally { foreach (var client in clients) client.Dispose(); }
    }
}
