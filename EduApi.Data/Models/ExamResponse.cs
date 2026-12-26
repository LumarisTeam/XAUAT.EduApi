using System.Text.Json.Serialization;

namespace EduApi.Data.Models;

[Serializable]
public class ExamInfo
{
    public string Name { get; set; } = "";
    public string Time { get; set; } = "";
    public string Location { get; set; } = "";
    public string Seat { get; set; } = "";
}

public class ExamResponse
{
    public List<ExamInfo> Exams { get; set; } = [];
    public bool CanClick { get; set; }
    public string? Error { get; set; }

    /// <summary>
    /// 数据不是本次上游确认的结果：来自库内旧记录，或考试表无法判定为空。
    /// 随缓存保存，仅在为 true 时出现在 JSON 里。共享数据同步不得把它当作最新数据发布。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsUnconfirmed { get; set; }
}