namespace EduApi.Data.Models;

/// <summary>
/// WebView 登录入口信息。
/// <para>
/// 客户端在 WebView 中打开 <see cref="Url"/> 完成学校统一认证（MFA / 改密都在学校页面上完成），
/// 登录成功、页面落到 <see cref="CookieHost"/> 后，用原生 cookie API 读取该站点的 cookie。
/// </para>
/// </summary>
public sealed class WebViewLoginUrlResponse
{
    /// <summary>WebView 直接打开的 CAS 登录页地址（已带 <c>service</c> 参数）。</summary>
    public string Url { get; set; } = "";

    /// <summary>登录成功后 CAS 回跳的教务入口地址，用于客户端判断何时读取 cookie。</summary>
    public string ServiceUrl { get; set; } = "";

    /// <summary>
    /// 需要读取 cookie 的 host（<c>swjw.xauat.edu.cn</c>）。
    /// 只取该 host 下 <c>Path=/student</c> 的 <c>__pstsid__</c> / <c>SESSION</c>。
    /// </summary>
    public string CookieHost { get; set; } = "";
}

/// <summary>WebView 登录 cookie 的校验结果。</summary>
public sealed class WebViewLoginStatusResponse
{
    /// <summary>cookie 对应的学号（上游反解；多学号时以逗号分隔）。</summary>
    public string StudentId { get; set; } = "";
}
