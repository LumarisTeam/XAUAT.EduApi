using EduApi.Data.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using XAUAT.EduApi.Controllers.V1;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Localization;

namespace XAUAT.EduApi.Tests.Controllers;

/// <summary>
/// WebView 登录端点的契约：只校验 cookie、仅本科生、错误映射。
/// 沿用仓库既有风格：直接 new 控制器 + DefaultHttpContext。
/// </summary>
public class WebViewLoginControllerTests
{
    private static readonly ILanguageResolver LanguageResolver = new HeaderLanguageResolver();
    private static readonly IApiMessageLocalizer MessageLocalizer = new ApiMessageLocalizer();

    [Fact]
    public void GetLoginUrl_ShouldReturnUrlPayload()
    {
        var service = new Mock<IWebViewLoginService>();
        service.Setup(x => x.GetLoginUrl()).Returns(new WebViewLoginUrlResponse
        {
            Url = "https://authserver.xauat.edu.cn/authserver/login?service=...",
            ServiceUrl = "https://swjw.xauat.edu.cn/student/sso/login",
            CookieHost = "swjw.xauat.edu.cn"
        });

        var result = CreateController(service).GetLoginUrl();

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsType<ApiResponse<WebViewLoginUrlResponse>>(ok.Value);
        Assert.Equal(ApiCodes.Success, payload.Code);
        Assert.Equal("swjw.xauat.edu.cn", payload.Data!.CookieHost);
        service.Verify(x => x.GetLoginUrl(), Times.Once);
    }

    [Fact]
    public void GetLoginUrl_GraduateMode_ShouldReturnBadRequest_WithoutCallingService()
    {
        var service = new Mock<IWebViewLoginService>();

        var result = CreateController(service, headerValue: "1").GetLoginUrl();

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        var payload = Assert.IsType<ApiResponse<object>>(badRequest.Value);
        Assert.Equal(ApiCodes.ParamError, payload.Code);
        Assert.Equal(MessageLocalizer.Get("zh", ApiMessageKey.WebViewUndergraduateOnly), payload.Message);
        service.Verify(x => x.GetLoginUrl(), Times.Never);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("graduate")]
    public void GetLoginUrl_InvalidMode_ShouldReturnInvalidLoginMode(string headerValue)
    {
        var service = new Mock<IWebViewLoginService>();

        var result = CreateController(service, headerValue: headerValue).GetLoginUrl();

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        var payload = Assert.IsType<ApiResponse<object>>(badRequest.Value);
        Assert.Equal(ApiCodes.ParamError, payload.Code);
        Assert.Equal(MessageLocalizer.Get("zh", ApiMessageKey.InvalidLoginMode), payload.Message);
        service.Verify(x => x.GetLoginUrl(), Times.Never);
    }

    [Fact]
    public async Task GetStatus_WithoutCookie_ShouldReturnBadRequest()
    {
        var service = new Mock<IWebViewLoginService>();

        var result = await CreateController(service).GetStatus();

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        var payload = Assert.IsType<ApiResponse<object>>(badRequest.Value);
        Assert.Equal(ApiCodes.ParamError, payload.Code);
        Assert.Equal(MessageLocalizer.Get("zh", ApiMessageKey.WebViewCookieRequired), payload.Message);
        service.Verify(x => x.ValidateAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task GetStatus_ValidCookie_ShouldReturnStudentId_AndNoStore()
    {
        var service = new Mock<IWebViewLoginService>();
        service.Setup(x => x.ValidateAsync("__pstsid__=abc; SESSION=def"))
            .ReturnsAsync(new WebViewLoginStatusResponse { StudentId = "20230001" });
        var controller = CreateController(service, cookie: "__pstsid__=abc; SESSION=def");

        var result = await controller.GetStatus();

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsType<ApiResponse<WebViewLoginStatusResponse>>(ok.Value);
        Assert.Equal("20230001", payload.Data!.StudentId);
        // 响应随 xauat 头变化，不能被中间层缓存
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task GetStatus_InvalidCookie_ShouldReturnUnauthorized()
    {
        var service = new Mock<IWebViewLoginService>();
        service.Setup(x => x.ValidateAsync(It.IsAny<string>()))
            .ThrowsAsync(new UnAuthenticationError());

        var result = await CreateController(service, cookie: "__pstsid__=expired").GetStatus();

        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result.Result);
        var payload = Assert.IsType<ApiResponse<object>>(unauthorized.Value);
        Assert.Equal(ApiCodes.AuthFailed, payload.Code);
        Assert.Equal(MessageLocalizer.Get("zh", ApiMessageKey.AuthenticationFailed), payload.Message);
    }

    [Fact]
    public async Task GetStatus_GraduateMode_ShouldReturnBadRequest_WithoutCallingService()
    {
        var service = new Mock<IWebViewLoginService>();

        var result = await CreateController(service, headerValue: "1", cookie: "__pstsid__=abc").GetStatus();

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        var payload = Assert.IsType<ApiResponse<object>>(badRequest.Value);
        Assert.Equal(MessageLocalizer.Get("zh", ApiMessageKey.WebViewUndergraduateOnly), payload.Message);
        service.Verify(x => x.ValidateAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task GetStatus_RateLimited_ShouldReturn429WithRetryAfter()
    {
        var service = new Mock<IWebViewLoginService>();
        service.Setup(x => x.ValidateAsync(It.IsAny<string>()))
            .ThrowsAsync(new RateLimitException(30));
        var controller = CreateController(service, cookie: "__pstsid__=abc");

        var result = await controller.GetStatus();

        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status429TooManyRequests, objectResult.StatusCode);
        Assert.Equal("30", controller.Response.Headers.RetryAfter.ToString());
        var payload = Assert.IsType<ApiResponse<object>>(objectResult.Value);
        Assert.Equal(ApiCodes.RateLimited, payload.Code);
    }

    [Fact]
    public async Task GetStatus_UpstreamUnreachable_ShouldReturn502()
    {
        var service = new Mock<IWebViewLoginService>();
        service.Setup(x => x.ValidateAsync(It.IsAny<string>()))
            .ThrowsAsync(new HttpRequestException("boom"));

        var result = await CreateController(service, cookie: "__pstsid__=abc").GetStatus();

        Assert502(result.Result);
    }

    [Fact]
    public async Task GetStatus_Timeout_ShouldReturn502()
    {
        var service = new Mock<IWebViewLoginService>();
        service.Setup(x => x.ValidateAsync(It.IsAny<string>()))
            .ThrowsAsync(new TaskCanceledException("timeout"));

        var result = await CreateController(service, cookie: "__pstsid__=abc").GetStatus();

        Assert502(result.Result);
    }

    private static void Assert502(ActionResult? result)
    {
        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status502BadGateway, objectResult.StatusCode);
        var payload = Assert.IsType<ApiResponse<object>>(objectResult.Value);
        Assert.Equal(ApiCodes.UpstreamError, payload.Code);
    }

    private static WebViewLoginController CreateController(
        Mock<IWebViewLoginService> service, string? headerValue = null, string? cookie = null)
        => new(service.Object, Mock.Of<ILogger<WebViewLoginController>>(), LanguageResolver, MessageLocalizer)
        {
            ControllerContext = BuildContext(headerValue, cookie)
        };

    private static ControllerContext BuildContext(string? headerValue, string? cookie)
    {
        var httpContext = new DefaultHttpContext();

        if (headerValue is not null)
        {
            httpContext.Request.Headers[LoginModeExtensions.HeaderName] = headerValue;
        }

        if (!string.IsNullOrEmpty(cookie))
        {
            httpContext.Request.Headers["xauat"] = cookie;
        }

        return new ControllerContext { HttpContext = httpContext };
    }
}
