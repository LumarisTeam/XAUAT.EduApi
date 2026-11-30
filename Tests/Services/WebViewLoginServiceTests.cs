using Moq;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Services;

namespace XAUAT.EduApi.Tests.Services;

public class WebViewLoginServiceTests
{
    [Fact]
    public void GetLoginUrl_ShouldMatchServerSideLoginUrl()
    {
        var service = new WebViewLoginService(Mock.Of<ICookieCodeService>());

        var result = service.GetLoginUrl();

        // 必须与服务端登录页 GET 完全一致，见 XauatSsoClient.LoginAsync
        Assert.Equal(
            "https://authserver.xauat.edu.cn/authserver/login?service=https%3A%2F%2Fswjw.xauat.edu.cn%2Fstudent%2Fsso%2Flogin",
            result.Url);
        // 生产出网到 authserver 的 80 端口会超时，必须走 HTTPS
        Assert.StartsWith("https://", result.Url);
        Assert.Equal("https://swjw.xauat.edu.cn/student/sso/login", result.ServiceUrl);
        Assert.Equal("swjw.xauat.edu.cn", result.CookieHost);
    }

    [Fact]
    public async Task ValidateAsync_ShouldReturnStudentId_AndPassCookieVerbatim()
    {
        var codes = new Mock<ICookieCodeService>();
        codes.Setup(x => x.GetCode("__pstsid__=abc; SESSION=def")).ReturnsAsync("20230001");
        var service = new WebViewLoginService(codes.Object);

        var result = await service.ValidateAsync("__pstsid__=abc; SESSION=def");

        Assert.Equal("20230001", result.StudentId);
        codes.Verify(x => x.GetCode("__pstsid__=abc; SESSION=def"), Times.Once);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/student/login")]
    public async Task ValidateAsync_ShouldThrowUnAuthenticationError_WhenCodeIsNotStudentId(string code)
    {
        var codes = new Mock<ICookieCodeService>();
        codes.Setup(x => x.GetCode(It.IsAny<string>())).ReturnsAsync(code);
        var service = new WebViewLoginService(codes.Object);

        await Assert.ThrowsAsync<UnAuthenticationError>(() => service.ValidateAsync("__pstsid__=bad"));
    }
}
