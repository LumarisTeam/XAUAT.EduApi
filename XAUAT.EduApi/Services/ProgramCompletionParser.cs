using System.Text.RegularExpressions;
using HtmlAgilityPack;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace XAUAT.EduApi.Services;

public sealed record ProgramModule
{
    public string? CultivateType { get; init; }
    public string Name { get; init; } = "";
    public double RequiredCredits { get; init; }
    public double PassedCredits { get; init; }
    public double TakingCredits { get; init; }
    public int RequiredSubModules { get; init; }
    public int PassedSubModules { get; init; }
    public string? Status { get; init; }
    public ProgramModule[] Children { get; init; } = [];
    public ModuleCourse[] Courses { get; init; } = [];
    public ModuleCourse[] OuterCourses { get; init; } = [];
}

public sealed record ModuleCourse(string Name, string? Code, double Credits, bool? Compulsory,
    string[] Terms, string? Grade, string? Gp, string? Status, string? SystemStatus, string? Remark);

public static partial class ProgramCompletionParser
{
    [GeneratedRegex(@"(?m)^\s*var\s+model\s*=\s*(?=\{)")]
    private static partial Regex ModelAssignment();

    public static IEnumerable<(string StudentId, string Type)> ReadPlans(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        foreach (var panel in document.DocumentNode.Descendants("div").Where(node => node.HasClass("student-panel-body")))
        {
            var type = panel.SelectSingleNode(".//dt[normalize-space(.)='培养类型']/following-sibling::dd[1]");
            var button = panel.SelectSingleNode(".//button[@value]");
            var id = button?.GetAttributeValue("value", "").Trim();
            if (type == null || string.IsNullOrEmpty(id) || !id.All(char.IsAsciiDigit)) continue;
            yield return (id, HtmlEntity.DeEntitize(type.InnerText).Trim());
        }
    }

    public static ProgramModule Parse(string html, string studentId)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        foreach (var script in document.DocumentNode.Descendants("script"))
        {
            var text = script.InnerHtml;
            var match = ModelAssignment().Match(text);
            if (!match.Success) continue;

            // Read just the single-quoted object literal, never execute the page's scripts.
            using var reader = new JsonTextReader(new StringReader(text[(match.Index + match.Length)..]))
            {
                DateParseHandling = DateParseHandling.None
            };
            var model = JObject.Load(reader);
            if ((string?)model["student"]?["id"] != studentId)
                throw new Exceptions.UnAuthenticationError();
            if (model["moduleList"] is not JArray || model["requireInfo"]?["credits"] == null)
                throw new InvalidDataException("Incomplete program model");
            return ReadModule(model, true) with
            {
                CultivateType = (model["student"]?["cultivateType"] as JObject)?.Value<string>("nameZh")?.Trim()
            };
        }
        throw new InvalidDataException("Missing program completion model");
    }

    private static string? Status(JToken? value) => (value as JObject)?.Value<string>("$name");

    private static ProgramModule ReadModule(JObject node, bool root = false)
    {
        var required = node["requireInfo"] as JObject;
        var summary = node["completionSummary"] as JObject;
        return new ProgramModule
        {
            Name = node.Value<string>("nameZh") ?? "",
            RequiredCredits = required?.Value<double?>("credits") ?? 0,
            PassedCredits = summary?.Value<double?>("passedCredits") ?? 0,
            TakingCredits = summary?.Value<double?>("takingCredits") ?? 0,
            RequiredSubModules = required?.Value<int?>("subModuleNum") ?? 0,
            PassedSubModules = summary?.Value<int?>("passedSubModuleNum") ?? 0,
            Status = Status(node["finalResultType"]),
            Children = (node[root ? "moduleList" : "children"] as JArray)?.OfType<JObject>()
                .Select(child => ReadModule(child)).ToArray() ?? [],
            Courses = ReadCourses(node["courseList"]),
            OuterCourses = root ? ReadCourses(node["outerCourseList"]) : []
        };
    }

    private static ModuleCourse[] ReadCourses(JToken? list) =>
        (list as JArray)?.OfType<JObject>().Select(course => new ModuleCourse(
            course.Value<string>("nameZh") ?? "", course.Value<string>("code"),
            course.Value<double?>("credits") ?? 0, course.Value<bool?>("compulsory"),
            (course["terms"] as JArray)?.OfType<JObject>().Select(term => Status(term)?.Replace("TERM_", ""))
                .OfType<string>().ToArray() ?? [],
            course.Value<string>("gradeStr"), course.Value<string>("gp"),
            Status(course["finalResultType"]), Status(course["systemResultType"]), course.Value<string>("remark")
        )).ToArray() ?? [];
}
