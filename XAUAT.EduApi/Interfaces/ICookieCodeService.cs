namespace XAUAT.EduApi.Interfaces;

public interface ICookieCodeService
{
    Task<string> GetCode(string cookies);

    /// <summary>
    /// 与 <see cref="GetCode"/> 相同，但教务系统返回 5xx 时抛 <see cref="HttpRequestException"/>，
    /// 让调用方能区分「上游故障」与「cookie 失效」。
    /// </summary>
    /// <param name="cookies">教务 cookie</param>
    /// <param name="refresh">跳过已缓存的身份，重新向教务系统确认</param>
    Task<string> ResolveCode(string cookies, bool refresh);

    Task<string> ResolveLiveAsync(string cookies, CancellationToken token);

    string ParseCookie(IEnumerable<string> cookies);
}
