using XAUAT.EduApi.Caching;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Interfaces;

namespace XAUAT.EduApi.Services;

public enum StudentOwnership
{
    Owned,

    /// <summary>没有教务会话，或教务系统不认这个会话。</summary>
    NotSignedIn,

    /// <summary>会话有效，但请求了不属于本人的学籍。</summary>
    NotOwner
}

/// <summary>
/// 核实请求里的学籍 ID 属于当前教务会话。
/// <para>
/// 课程、考试、成绩和培养方案的缓存与数据库记录都以学籍 ID 为键，命中时不会访问教务系统，
/// 所以不能指望学校替我们拒绝越权请求，必须在读取之前核实。
/// </para>
/// </summary>
public class StudentOwnershipVerifier(
    ICookieCodeService identity, ICacheService cache, ITestAccountResolver testAccounts)
{
    /// <summary>会话与学籍的对应关系不会改变，只会新增学籍，因此可以比会话身份缓存得更久。</summary>
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(2);

    /// <param name="requested">请求中的原始值，多个学籍 ID 用逗号分隔。</param>
    /// <exception cref="HttpRequestException">教务系统暂时不可用，无法核实。</exception>
    public async Task<StudentOwnership> VerifyAsync(string cookie, string requested)
    {
        var ids = requested.Split(',', StringSplitOptions.TrimEntries);
        // 测试账号只会读到测试数据。按学号识别时必须每一个都是，否则可以夹带其他人的学籍。
        if (testAccounts.IsTestAccount(cookie: cookie) || ids.All(id => testAccounts.IsTestAccount(studentId: id)))
            return StudentOwnership.Owned;

        var session = HttpContextStudentExtensions.CreateCookieRateLimitIdentity(cookie);
        if (session is null) return StudentOwnership.NotSignedIn;
        if (!ids.All(IsStudentId)) return StudentOwnership.NotOwner;

        var key = $"eduapi:verified-student-ids:{session}";
        var known = await cache.GetAsync<string[]>(key);
        if (known != null && ids.All(known.Contains)) return StudentOwnership.Owned;

        // 对不上时重新确认一次：账号可能刚增加了学籍。
        var owned = (await identity.ResolveCode(cookie, refresh: known != null))
            .Split(',', StringSplitOptions.TrimEntries).Where(IsStudentId).ToArray();
        if (owned.Length == 0) return StudentOwnership.NotSignedIn;
        await cache.SetAsync(key, owned, Lifetime);
        return ids.All(owned.Contains) ? StudentOwnership.Owned : StudentOwnership.NotOwner;
    }

    private static bool IsStudentId(string value) => value.Length > 0 && value.All(char.IsAsciiDigit);
}
