using XAUAT.EduApi.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using XAUAT.EduApi.Caching;
using XAUAT.EduApi.Filters;
using XAUAT.EduApi.Localization;
using System.Text;
using System.Text.Json;
using EduApi.Data.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;
using XAUAT.EduApi.Controllers.V1;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Services;

namespace XAUAT.EduApi.Tests;

public class AssistantFlowTests
{
    [Fact]
    public void AssistantSettings_PreferNewKeysEvenWhenDisabledOrCleared()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Assistant:Enabled"] = "true",
            ["Assistant:Undergraduate"] = "true",
            ["Assistant:AllowInternalHttp"] = "true",
            ["Assistant:ChatUrl"] = "https://fixture.internal/v1/chat",
            ["Assistant:ChatKey"] = "old-chat",
            ["Assistant:CallbackKey"] = "old-worker"
        }).Build();
        var options = new AssistantOptions(config);
        Assert.True(options.Enabled && options.Undergraduate && options.AllowInternalHttp);
        Assert.Equal("https://fixture.internal/v1/chat", options.ChatUrl);
        Assert.Equal("old-chat", options.ChatKey);
        Assert.Equal("old-worker", options.CallbackKey);

        config["ASSISTANT_ENABLED"] = "false";
        config["ASSISTANT_UNDERGRADUATE"] = "invalid";
        config["ASSISTANT_ALLOW_INTERNAL_HTTP"] = "false";
        config["ASSISTANT_CHAT_URL"] = "http://xauat-data-ai:8080/v1/chat";
        config["ASSISTANT_CHAT_KEY"] = "new-chat";
        config["ASSISTANT_CALLBACK_KEY"] = "";
        Assert.False(options.Enabled);
        Assert.False(options.Undergraduate);
        Assert.False(options.AllowInternalHttp);
        Assert.Equal("http://xauat-data-ai:8080/v1/chat", options.ChatUrl);
        Assert.Equal("new-chat", options.ChatKey);
        Assert.Equal("", options.CallbackKey);
    }

    sealed class Worker(Func<HttpRequestMessage, Task> inspect) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await inspect(request);
            return new HttpResponseMessage
            {
                Content = new StringContent("event: text\ndata: {}\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    [Theory]
    [InlineData(null, "0", "login_required")]
    [InlineData("fixture", "1", "exam_disabled")]
    [InlineData("fixture", "0", "granted")]
    [InlineData("fixture", "0", "granted", true)]
    public async Task Chat_RebuildsRequestAndRevokesAtEnd(string? cookie, string mode, string expected, bool internalHttp = false)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ASSISTANT_ENABLED"] = "true",
            ["ASSISTANT_UNDERGRADUATE"] = "true",
            ["ASSISTANT_CHAT_KEY"] = "chat",
            ["ASSISTANT_CALLBACK_KEY"] = "worker",
            ["ASSISTANT_ALLOW_INTERNAL_HTTP"] = internalHttp.ToString(),
            ["ASSISTANT_CHAT_URL"] = internalHttp ? "http://xauat-data-ai:8080/v1/chat" : "https://fixture.internal/v1/chat"
        }).Build();
        var grants = new AssistantGrants();
        var identity = new Mock<ICookieCodeService>();
        identity.Setup(i => i.ResolveLiveAsync("fixture", It.IsAny<CancellationToken>())).ReturnsAsync("101");
        var factory = new Mock<IHttpClientFactory>();
        AssistantController Controller() => new(new AssistantOptions(config), grants, factory.Object, identity.Object, Mock.Of<ITestAccountResolver>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        string? issued = null;
        var verified = false;
        factory.Setup(f => f.CreateClient("AssistantChat")).Returns(() => new HttpClient(new Worker(async req =>
        {
            Assert.Equal(config["ASSISTANT_CHAT_URL"], req.RequestUri!.AbsoluteUri);
            Assert.Equal(expected, req.Headers.GetValues("X-Assistant-Access").Single());
            Assert.Equal("chat", req.Headers.GetValues("X-Assistant-Service").Single());
            Assert.False(req.Headers.Contains("xauat") || req.Headers.Contains("Cookie") || req.Headers.Contains("x-loginMode"));
            Assert.Equal("""{"message":"question"}""", await req.Content!.ReadAsStringAsync());
            issued = req.Headers.Authorization?.Parameter;
            if (expected == "granted")
            {
                Assert.NotEqual("forged", issued);
                Assert.NotNull(issued);
                // Leave one grant unused to verify cleanup when the stream closes.
                if (internalHttp)
                    Assert.Equal(UserDataScopes.Exams, grants.Consume(issued, "worker", UserDataScopes.Exams)?.Scope);
            }
            else Assert.Null(issued);
            verified = true;
        })));
        var chat = Controller();
        chat.Request.Method = "POST";
        chat.Request.ContentType = "application/json";
        chat.Request.Headers["x-loginMode"] = mode;
        chat.Request.Headers.Authorization = "Bearer forged";
        if (cookie != null) chat.Request.Headers["xauat"] = cookie;
        chat.Request.Body = new MemoryStream("""{"message":" question "}"""u8.ToArray());
        chat.Response.Body = new MemoryStream();
        Assert.IsType<EmptyResult>(await chat.Chat());
        Assert.True(verified);
        if (issued != null) Assert.Null(grants.Consume(issued, "worker", UserDataScopes.Exams));
    }

    [Theory]
    [InlineData("false", "http://xauat-data-ai:8080/v1/chat")]
    [InlineData("true", "http://xauat-data-ai.example:8080/v1/chat")]
    [InlineData("true", "http://xauat-data-ai:8082/v1/chat")]
    [InlineData("true", "http://xauat-data-ai:8080/v1/chat?x=1")]
    [InlineData("true", "http://xauat-data-ai:8080/v1/other/../chat")]
    [InlineData("true", "http://user@xauat-data-ai:8080/v1/chat")]
    [InlineData("true", "http://xauat-data-ai:8080/v1/chat#fragment")]
    public async Task Chat_RejectsUntrustedHttpBeforeIssuingGrant(string enabled, string url)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ASSISTANT_ENABLED"] = "true",
            ["ASSISTANT_CHAT_KEY"] = "chat",
            ["ASSISTANT_CALLBACK_KEY"] = "worker",
            ["ASSISTANT_ALLOW_INTERNAL_HTTP"] = enabled,
            ["ASSISTANT_CHAT_URL"] = url
        }).Build();
        var factory = new Mock<IHttpClientFactory>();
        var controller = new AssistantController(new AssistantOptions(config), new AssistantGrants(), factory.Object,
            Mock.Of<ICookieCodeService>(), Mock.Of<ITestAccountResolver>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Method = "POST";
        Assert.Equal(503, Assert.IsType<ObjectResult>(await controller.Chat()).StatusCode);
        factory.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExamRoute_SeparatesCookieAndScopedGrant()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["ASSISTANT_ENABLED"] = "true";
        builder.Configuration["ASSISTANT_UNDERGRADUATE"] = "true";
        builder.Configuration["ASSISTANT_ALLOW_INTERNAL_HTTP"] = "true";
        builder.Configuration["ASSISTANT_CALLBACK_KEY"] = "worker";
        var grants = new AssistantGrants();
        var exams = new Mock<IExamService>();
        exams.Setup(e => e.GetLiveAsync("fixture", "101", It.IsAny<CancellationToken>())).ReturnsAsync(new ExamResponse
        {
            Exams = [new ExamInfo { Name = "Math", Time = "2027-01-08 09:00-11:00", Location = "A", Seat = "hidden" }]
        });
        exams.Setup(e => e.GetExamArrangementsAsync("fixture", null, It.IsAny<string>(), It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync(new ExamResponse { Exams = [new ExamInfo { Seat = "app-only" }] });
        builder.Services.AddSingleton<AssistantOptions>().AddSingleton(grants).AddSingleton(exams.Object)
            .AddSingleton(Mock.Of<ICookieCodeService>()).AddSingleton(Mock.Of<ICacheService>())
            .AddSingleton(Mock.Of<ITestAccountResolver>()).AddSingleton(Mock.Of<IStudentRateLimitState>())
            .AddSingleton(Mock.Of<ILanguageResolver>()).AddSingleton(Mock.Of<IApiMessageLocalizer>())
            .AddScoped<StudentOwnershipVerifier>().AddScoped<EduCrawlerRateLimitFilter>();
        builder.Services.AddControllers().AddApplicationPart(typeof(ExamController).Assembly);
        await using var app = builder.Build();
        app.UseRouting().UseMiddleware<AssistantGrantMiddleware>();
        app.MapControllers();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var normal = new HttpRequestMessage(HttpMethod.Get, "/v1/exam");
        normal.Headers.Add("xauat", "fixture");
        Assert.Contains("app-only", await (await client.SendAsync(normal)).Content.ReadAsStringAsync());

        string Issue() => grants.Issue(new("fixture", "101", "worker", UserDataScopes.Exams, default));
        var grant = Issue();
        async Task<string> Read(int status, string path = "/v1/exam", string? service = "worker",
            string host = "xauat-eduapi:8080", bool mixed = false)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Host = host;
            request.Headers.Authorization = new("Bearer", grant);
            if (service != null) request.Headers.Add("X-Assistant-Service", service);
            if (mixed) request.Headers.Add("xauat", "other");
            using var response = await client.SendAsync(request);
            Assert.Equal(status, (int)response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            return await response.Content.ReadAsStringAsync();
        }
        app.Configuration["ASSISTANT_UNDERGRADUATE"] = "false";
        await Read(403);
        app.Configuration["ASSISTANT_UNDERGRADUATE"] = "true";
        await Read(403, host: "public.example");
        await Read(403, service: null);
        await Read(403, service: "wrong");
        await Read(403, "/v1/other");
        await Read(400, mixed: true);
        await Read(400, "/v1/exam?studentId=2");
        using var body = JsonDocument.Parse(await Read(200));
        Assert.Equal(0, body.RootElement.GetProperty("code").GetInt32());
        Assert.Equal(1, body.RootElement.GetProperty("total").GetInt32());
        Assert.Equal("""[{"name":"Math","time":"2027-01-08 09:00-11:00","location":"A"}]""", body.RootElement.GetProperty("data").GetRawText());
        await Read(401);
        grant = Issue();
        exams.Setup(e => e.GetLiveAsync("fixture", "101", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExamResponse { IsUnconfirmed = true });
        await Read(503);
        grant = Issue();
        exams.Setup(e => e.GetLiveAsync("fixture", "101", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExamResponse { Exams = [] });
        using var empty = JsonDocument.Parse(await Read(200));
        Assert.Equal(0, empty.RootElement.GetProperty("code").GetInt32());
        Assert.Equal(0, empty.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(0, empty.RootElement.GetProperty("data").GetArrayLength());
        await app.StopAsync();
    }
}
