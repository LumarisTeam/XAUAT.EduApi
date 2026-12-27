namespace XAUAT.EduApi.Services;

/// <summary>用户可以授予密钥的一项权限，全部只读。</summary>
/// <param name="Scope">写入密钥记录的权限代码。</param>
/// <param name="Name">客户端没有本地化文案时显示的名称。</param>
/// <param name="Resource">内部数据接口的资源名；为空表示只影响其他资源返回的字段。</param>
/// <param name="Sensitive">客户端不应默认勾选。</param>
/// <param name="Exclusive">不能与其他权限放在同一把密钥里。</param>
/// <param name="Requires">必须同时授予的权限。</param>
public sealed record UserDataScope(string Scope, string Name, string? Resource,
    bool Sensitive = false, bool Exclusive = false, string? Requires = null);

/// <summary>
/// 本校支持的权限目录。只收录能由教务会话确认归属的数据：
/// 校园卡和电费接口只认卡号或宿舍链接，无法确认是不是本人的，因此不在其中。
/// </summary>
public static class UserDataScopes
{
    public const string Courses = "courses:read";
    public const string Exams = "exams:read";
    public const string ExamSeats = "exams.seat:read";
    public const string Scores = "scores:read";
    public const string Progress = "progress:read";
    public const string Program = "program:read";
    public const string Calendar = "calendar:read";

    /// <summary>
    /// 顺序同时是同步顺序，请求最多的成绩排在最后。权限代码不能是另一个代码的子串，快照清理按包含关系匹配。
    /// 日历密钥写在订阅网址里，容易随日志和截图泄露，所以只能单独使用。
    /// </summary>
    public static readonly IReadOnlyList<UserDataScope> All =
    [
        new(Courses, "课程", "courses"),
        new(Exams, "考试安排", "exams"),
        new(ExamSeats, "考试座位号", null, Requires: Exams),
        new(Calendar, "日历订阅", "calendar", Exclusive: true),
        new(Program, "培养方案课程", "program"),
        new(Progress, "学业进度", "progress", Sensitive: true),
        new(Scores, "成绩、绩点和学分", "scores", Sensitive: true)
    ];

    public static UserDataScope? Find(string scope) => All.FirstOrDefault(s => s.Scope == scope);

    /// <summary>返回排序去重后的权限；为空、含未知权限或组合不允许时返回 null。</summary>
    public static string? Normalize(IEnumerable<string>? scopes)
    {
        var set = (scopes ?? []).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (set.Length == 0) return null;
        foreach (var scope in set)
        {
            var known = scope == null ? null : Find(scope);
            if (known == null || (known.Exclusive && set.Length > 1) ||
                (known.Requires != null && !set.Contains(known.Requires))) return null;
        }
        return string.Join(' ', set);
    }

    /// <summary>这些权限需要的快照，按同步顺序排列。</summary>
    public static string[] Snapshots(IEnumerable<string> scopes)
    {
        var set = scopes.ToHashSet();
        return All.Where(s => s.Resource != null && set.Contains(s.Scope)).Select(s => s.Scope).ToArray();
    }

    public static bool IsExclusive(string scopes) => scopes.Split(' ').Any(s => Find(s)?.Exclusive == true);
}
