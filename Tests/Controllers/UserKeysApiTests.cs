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

    private async Task Sync(string session, string cookie)
        => Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "/v1/me/sync", new { cookie }, session)).Status);

    private async Task<(string Id, string Token)> CreateKey(string session, string purpose, params string[] scopes)
    {
        var (status, body, _) = await Send(HttpMethod.Post, "/v1/me/keys",
            new { name = "pc", purpose, scopes, expiresInDays = 90, operationId = Guid.NewGuid().ToString("N") }, session);
        Assert.Equal(HttpStatusCode.OK, status);
        return (body.GetProperty("key").GetProperty("id").GetString()!, body.GetProperty("token").GetString()!);
    }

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
        AssertError(HttpStatusCode.Conflict, "sync_required", await Send(HttpMethod.Post, "/v1/me/keys",
            new { name = "pc", purpose = "mcp", scopes = new[] { "courses:read" }, expiresInDays = 90, operationId = Guid.NewGuid().ToString("N") }, session));
        var empty = await Send(HttpMethod.Get, "/v1/me/sync", bearer: session);
        Assert.Equal(HttpStatusCode.OK, empty.Status);
        Assert.Equal(JsonValueKind.Null, empty.Body.GetProperty("syncedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, empty.Body.GetProperty("expiresAt").ValueKind);

        await Sync(session, "c");

        var status = await Send(HttpMethod.Get, "/v1/me/sync", bearer: session);
        Assert.InRange(status.Body.GetProperty("syncedAt").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow);
        Assert.InRange(status.Body.GetProperty("expiresAt").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddDays(29), DateTimeOffset.UtcNow.AddDays(30));
        Assert.EndsWith("Z", status.Body.GetProperty("expiresAt").GetString());

        var mcp = await CreateKey(session, "mcp", "courses:read");
        var introspection = await Send(HttpMethod.Post, "/v1/internal/mcp/introspect", new { token = mcp.Token }, service: ServiceToken);
        Assert.Equal(HttpStatusCode.OK, introspection.Status);
        var grant = introspection.Body.GetProperty("grant").GetString();
        var data = await Send(HttpMethod.Get, "/v1/internal/me/courses", bearer: grant, service: ServiceToken);
        Assert.Equal("高等数学", data.Body.GetProperty("data")[0].GetProperty("courseName").GetString());
        AssertError(HttpStatusCode.Forbidden, "insufficient_scope", await Send(HttpMethod.Get, "/v1/internal/me/exams", bearer: grant, service: ServiceToken));

        var cal = await CreateKey(session, "cal", "calendar:read");
        var ics = await _http.GetStringAsync("/v1/calendar/feed.ics?token=" + cal.Token);
        Assert.Contains("LOCATION:教室: 教学楼B202\r\n", ics);
        Assert.DoesNotContain("座位号", ics);

        var keys = await Send(HttpMethod.Get, "/v1/me/keys", bearer: session);
        Assert.Equal(2, keys.Body.GetArrayLength());
        Assert.EndsWith("Z", keys.Body[0].GetProperty("expiresAt").GetString());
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
        await Sync(session, "c");
        var key = await CreateKey(session, "mcp", "courses:read");
        var grant = (await Send(HttpMethod.Post, "/v1/internal/mcp/introspect", new { token = key.Token }, service: ServiceToken)).Body.GetProperty("grant").GetString();
        await using (var db = _factory.CreateDbContext())
            await db.UserAccessRecords.Where(k => k.Purpose == "snapshot").ExecuteDeleteAsync();
        AssertError(HttpStatusCode.Conflict, "sync_required", await Send(HttpMethod.Get, "/v1/internal/me/courses", bearer: grant, service: ServiceToken));
    }

    [Theory]
    [InlineData("GET", "/v1/me/keys")]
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
            "/v1/me/keys" when method == "POST" => new { name = "pc", purpose = "mcp", scopes = new[] { "courses:read" }, expiresInDays = 1, operationId = "x" },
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
        await Sync(session, "c");
        var before = (await Send(HttpMethod.Get, "/v1/me/sync", bearer: session)).Body.GetProperty("syncedAt").GetString();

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

        Assert.Equal(before, (await Send(HttpMethod.Get, "/v1/me/sync", bearer: session)).Body.GetProperty("syncedAt").GetString());
    }

    [Fact]
    public async Task Should_let_owner_manage_existing_key_after_student_record_is_added()
    {
        var first = await OpenSession("c1", "111222");
        await Sync(first, "c1");
        var key = await CreateKey(first, "cal", "calendar:read");

        var second = await OpenSession("c2", "333444,111222");

        Assert.Equal(key.Id, (await Send(HttpMethod.Get, "/v1/me/keys", bearer: second)).Body[0].GetProperty("id").GetString());
        var feed = await _http.GetAsync("/v1/calendar/feed.ics?token=" + key.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, feed.StatusCode);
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
        await Sync(student, "c");
        await CreateKey(student, "cal", "calendar:read");
        _identity.Invocations.Clear();
        var cookie = $"__pstsid__={TestMarker}; SESSION={TestMarker};";

        var (status, body, _) = await Send(HttpMethod.Post, "/v1/me/keys/session", new { cookie });
        Assert.Equal(HttpStatusCode.OK, status);
        var session = body.GetProperty("token").GetString()!;
        await Sync(session, cookie);
        await CreateKey(session, "cal", "calendar:read");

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
                slow.Add(Sync(session, $"c{i}"));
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
