using EduApi.Data.Models;

namespace XAUAT.EduApi.Interfaces;

/// <summary>
/// WebView 登录：客户端在学校统一认证页自行登录后，把教务系统 cookie 交给 API。
/// <para>
/// 只服务本科生教务（<c>swjw.xauat.edu.cn</c>），不建立服务端会话，也不写 Redis；
/// 客户端后续仍用 <c>Cookie</c> / <c>xauat</c> 头调用业务接口。
/// </para>
/// </summary>
public interface IWebViewLoginService
{
    /// <summary>返回 WebView 应打开的 CAS 登录地址（与服务端登录页 GET 完全一致）。</summary>
    WebViewLoginUrlResponse GetLoginUrl();

    /// <summary>
    /// 校验客户端交回的教务 cookie 并反解学号。
    /// 只接受 <c>Path=/student</c> 的教务会话 cookie（<c>__pstsid__</c> / <c>SESSION</c>）。
    /// </summary>
    /// <exception cref="Exceptions.UnAuthenticationError">cookie 无效或已过期 → 401。</exception>
    Task<WebViewLoginStatusResponse> ValidateAsync(string cookie);
}
