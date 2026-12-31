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
            ["Assistant:Enabled"] = "true",
            ["Assistant:Undergraduate"] = "true",
            ["Assistant:ChatKey"] = "chat",
            ["Assistant:CallbackKey"] = "worker",
            ["Assistant:AllowInternalHttp"] = internalHttp.ToString(),
            ["Assistant:ChatUrl"] = internalHttp ? "http://xauat-data-ai:8080/v1/chat" : "https://fixture.internal/v1/chat"
        }).Build();
        var grants = new AssistantGrants();
        var identity = new Mock<ICookieCodeService>();
        identity.Setup(i => i.ResolveLiveAsync("fixture", It.IsAny<CancellationToken>())).ReturnsAsync("101");
        var factory = new Mock<IHttpClientFactory>();
        var exams = new Mock<IExamService>();
        exams.Setup(e => e.GetLiveAsync("fixture", "101", It.IsAny<CancellationToken>())).ReturnsAsync(new ExamResponse
        {
            Exams = [new ExamInfo { Name = "Math", Time = "2027-01-08 09:00-11:00", Location = "A", Seat = "hidden" }]
        });
        AssistantController Controller() => new(config, grants, factory.Object, identity.Object, Mock.Of<ITestAccountResolver>(), exams.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        string? issued = null;
        var verified = false;
        factory.Setup(f => f.CreateClient("AssistantChat")).Returns(() => new HttpClient(new Worker(async req =>
        {
            Assert.Equal(config["Assistant:ChatUrl"], req.RequestUri!.AbsoluteUri);
            Assert.Equal(expected, req.Headers.GetValues("X-Assistant-Access").Single());
            Assert.Equal("chat", req.Headers.GetValues("X-Assistant-Service").Single());
            Assert.False(req.Headers.Contains("xauat") || req.Headers.Contains("Cookie") || req.Headers.Contains("x-loginMode"));
            Assert.Equal("""{"message":"question"}""", await req.Content!.ReadAsStringAsync());
            issued = req.Headers.Authorization?.Parameter;
            if (expected == "granted")
            {
                Assert.NotEqual("forged", issued);
                var callback = Controller();
                callback.Request.Headers.Authorization = "Bearer " + issued;
                callback.Request.Headers["X-Assistant-Service"] = "worker";
                if (internalHttp)
                {
                    callback.Request.Host = new HostString("public.example");
                    Assert.Equal(403, Assert.IsType<ObjectResult>(await callback.Exams()).StatusCode);
                    callback.Request.Host = new HostString("xauat-eduapi", 8080);
                }
                var result = Assert.IsType<OkObjectResult>(await callback.Exams());
                Assert.Equal("""{"exams":[{"name":"Math","time":"2027-01-08 09:00-11:00","location":"A"}]}""", JsonSerializer.Serialize(result.Value));
                Assert.Equal(401, Assert.IsType<ObjectResult>(await callback.Exams()).StatusCode);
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
        if (issued != null) Assert.Null(grants.Consume(issued, "worker"));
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
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["Assistant:Enabled"] = "true", ["Assistant:ChatKey"] = "chat", ["Assistant:CallbackKey"] = "worker",
            ["Assistant:AllowInternalHttp"] = enabled, ["Assistant:ChatUrl"] = url
        }).Build();
        var factory = new Mock<IHttpClientFactory>();
        var controller = new AssistantController(config, new AssistantGrants(), factory.Object,
            Mock.Of<ICookieCodeService>(), Mock.Of<ITestAccountResolver>(), Mock.Of<IExamService>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Method = "POST";
        Assert.Equal(503, Assert.IsType<ObjectResult>(await controller.Chat()).StatusCode);
        factory.VerifyNoOtherCalls();
    }
}
