using EduApi.Data.Models;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Login.Xauat;

namespace XAUAT.EduApi.Services;

/// <summary>
/// WebView 登录：登录动作由学校页面在客户端完成，服务端只负责给出登录地址并校验 cookie。
/// </summary>
public class WebViewLoginService(ICookieCodeService cookieCodeService) : IWebViewLoginService
{
    public WebViewLoginUrlResponse GetLoginUrl() => new()
    {
        // 必须与服务端登录页 GET 使用同一个地址与编码，见 XauatSsoClient.LoginAsync
        Url = $"{XauatConstants.AuthServerUrl}?service={XauatConstants.ServiceUrlEncoded}",
        ServiceUrl = XauatConstants.ServiceUrl,
        CookieHost = XauatConstants.StudentHost
    };

    public async Task<WebViewLoginStatusResponse> ValidateAsync(string cookie)
    {
        var studentId = await cookieCodeService.GetCode(cookie);

        // GetCode 在无缓存时可能原样返回登录页路径（如 /student/login）
        if (string.IsNullOrWhiteSpace(studentId) || studentId.StartsWith('/'))
        {
            throw new UnAuthenticationError();
        }

        return new WebViewLoginStatusResponse { StudentId = studentId };
    }
}
