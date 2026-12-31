using System.Text;
using System.Text.RegularExpressions;
using XAUAT.EduApi.Caching;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Interfaces;

namespace XAUAT.EduApi.Services;

public partial class CookieCodeService(
    IHttpClientFactory httpClientFactory,
    ICacheService? cacheService = null) : ICookieCodeService
{
    public Task<string> GetCode(string cookies) => GetCachedCode(cookies, throwOnServerError: false);

    public async Task<string> ResolveCode(string cookies, bool refresh)
    {
        var identity = HttpContextStudentExtensions.CreateCookieRateLimitIdentity(cookies);
        if (refresh && identity is not null && cacheService is not null)
        {
            await cacheService.RemoveAsync(CacheKey(identity), CacheLevel.Local);
        }

        return await GetCachedCode(cookies, throwOnServerError: true);
    }

    private static string CacheKey(string identity) => $"eduapi:student-id:{identity}";

    private async Task<string> GetCachedCode(string cookies, bool throwOnServerError)
    {
        var identity = HttpContextStudentExtensions.CreateCookieRateLimitIdentity(cookies);
        if (identity is null || cacheService is null)
        {
            return await FetchCode(cookies, throwOnServerError);
        }

        var code = await cacheService.GetOrCreateAsync<string?>(
            CacheKey(identity),
            async () =>
            {
                var result = await FetchCode(cookies, throwOnServerError);
                return string.IsNullOrWhiteSpace(result) || result.StartsWith('/') ? null : result;
            },
            TimeSpan.FromMinutes(20),
            CacheLevel.Local);
        return code ?? "";
    }

    public Task<string> ResolveLiveAsync(string cookies, CancellationToken token) =>
        FetchCode(cookies, true, token);

    private async Task<string> FetchCode(string cookies, bool throwOnServerError, CancellationToken token = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://swjw.xauat.edu.cn/student/for-std/precaution");
        request.Headers.Add("Cookie", cookies);

        using var httpClient = httpClientFactory.CreateClient(token.CanBeCanceled ? "AssistantSchool" : "DefaultClient");
        using var response = await httpClient.SendAsync(request, token);
        if (token.CanBeCanceled && !response.IsSuccessStatusCode)
        {
            if ((int)response.StatusCode == 401) throw new Exceptions.UnAuthenticationError();
            response.EnsureSuccessStatusCode();
        }
        response.ThrowIfRateLimited();
        if (throwOnServerError && (int)response.StatusCode >= 500)
        {
            throw new HttpRequestException("教务系统暂时不可用", null, response.StatusCode);
        }

        if (!response.IsSuccessStatusCode)
        {
            return "";
        }

        var a = request.RequestUri!.LocalPath.Replace("/student/precaution/index/", "");

        if (token.CanBeCanceled && (a == "/student/login" || a.StartsWith("/authserver/login", StringComparison.Ordinal)))
            throw new Exceptions.UnAuthenticationError();
        if (a != "/student/for-std/precaution") return a;
        var content = await response.Content.ReadAsStringAsync(token);

        content.ThrowIfAuthOrRateLimited();

        var matches = MyRegex().Matches(content);
        return matches.Count >= 1 ? string.Join(',', matches.Select(m => m.Groups[1].Value)) : "";
    }

    public string ParseCookie(IEnumerable<string> cookies)
    {
        var result = new StringBuilder();

        foreach (var cookie in cookies)
        {
            if (cookie.Contains("__pstsid__"))
            {
                result.Append(cookie).Append(';');
            }
            else if (cookie.Contains("SESSION"))
            {
                var sessionValue = cookie.Split('=')[1].Split(';')[0];
                result.Append("SESSION=").Append(sessionValue).Append(';');
            }
        }

        return result.ToString();
    }

    [GeneratedRegex("""value="(.*?)">""")]
    private static partial Regex MyRegex();
}