using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using XAUAT.EduApi.Controllers;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Logging;

namespace XAUAT.EduApi.Tests.Controllers;

/// <summary>
/// <see cref="LogsController"/> 的 source 分流：默认查本服务，<c>payment</c> 转发给 PaymentAPI。
/// <para>
/// 通过类实例构造/析构临时设置 <c>LOG_VIEW_TOKEN</c>，避免测试受运行环境里该变量的影响。
/// </para>
/// </summary>
public class LogsControllerTests : IDisposable
{
    private const string Token = "test-token";
    private readonly string? _originalToken = Environment.GetEnvironmentVariable("LOG_VIEW_TOKEN");

    public LogsControllerTests()
    {
        Environment.SetEnvironmentVariable("LOG_VIEW_TOKEN", Token);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LOG_VIEW_TOKEN", _originalToken);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task GetLogs_ShouldQueryLocalStore_ByDefault()
    {
        var store = new Mock<ILogStore>();
        store.Setup(x => x.Count(null, "hello")).Returns(1);
        store.Setup(x => x.Query(1, 50, null, "hello"))
            .Returns([new LogEntry(DateTimeOffset.UtcNow, "Information", "hello", "A", null)]);
        var controller = CreateController(store.Object, Mock.Of<IPaymentLogClient>());

        var result = await controller.GetLogs(search: "hello");

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var page = Assert.IsType<LogPageResponse>(ok.Value);
        Assert.Equal(1, page.Total);
        Assert.Equal("hello", Assert.Single(page.Items).Message);
    }

    [Fact]
    public async Task GetLogs_ShouldForwardToPaymentClient_WhenSourceIsPayment()
    {
        var expected = new LogPageResponse(1, 50, 1, 1,
            [new LogEntry(DateTimeOffset.UtcNow, "Warning", "payment", "PaymentService", null)]);
        var client = new Mock<IPaymentLogClient>();
        client.Setup(x => x.QueryAsync(1, 50, "Warning", "timeout", Token, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);
        var controller = CreateController(Mock.Of<ILogStore>(), client.Object);

        var result = await controller.GetLogs(level: "Warning", search: "timeout", source: "payment");

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Same(expected, ok.Value);
        client.VerifyAll();
    }

    [Fact]
    public async Task GetLogs_ShouldRejectUnknownSource()
    {
        var controller = CreateController(Mock.Of<ILogStore>(), Mock.Of<IPaymentLogClient>());

        var result = await controller.GetLogs(source: "login");

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task GetLogs_ShouldPropagatePaymentClientStatus()
    {
        var client = new Mock<IPaymentLogClient>();
        client.Setup(x => x.QueryAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PaymentLogQueryException(StatusCodes.Status502BadGateway, "PaymentAPI 日志接口返回 500"));
        var controller = CreateController(Mock.Of<ILogStore>(), client.Object);

        var result = await controller.GetLogs(source: "payment");

        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status502BadGateway, objectResult.StatusCode);
    }

    [Fact]
    public async Task GetLogs_ShouldReturnUnauthorized_WithoutToken()
    {
        var controller = CreateController(Mock.Of<ILogStore>(), Mock.Of<IPaymentLogClient>(), headerToken: null);

        var result = await controller.GetLogs();

        Assert.IsType<UnauthorizedResult>(result.Result);
    }

    private static LogsController CreateController(
        ILogStore store, IPaymentLogClient client, string? headerToken = Token)
    {
        var httpContext = new DefaultHttpContext();
        if (headerToken is not null)
        {
            httpContext.Request.Headers["X-Log-Token"] = headerToken;
        }

        return new LogsController(store, client)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }
}
