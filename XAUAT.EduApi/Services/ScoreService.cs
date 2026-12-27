using System.Text.RegularExpressions;
using EduApi.Data.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using XAUAT.EduApi.Caching;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Queues;
using XAUAT.EduApi.Repos;

namespace XAUAT.EduApi.Services;

/// <summary>一个学期的成绩，<c>Semester</c> 形如 2026-2027-1。</summary>
public sealed record SemesterScores(string Semester, List<ScoreResponse> Scores);

public interface IScoreService
{
    /// <summary>
    /// 全部学期的成绩，没有成绩的学期不列出。只返回上游确认过的结果：未登录、限流、上游失败或无法解析时抛异常，
    /// 不会把失败当成没有成绩。超过 <paramref name="deadline"/> 时抛 <see cref="TimeoutException"/>，已抓到的学期留在缓存中。
    /// </summary>
    Task<List<SemesterScores>> GetConfirmedScoresAsync(string studentId, string cookie, DateTime deadline);
    Task<List<ScoreResponse>> GetScoresAsync(string studentId, string semester, string cookie, string language = "zh");
    Task<SemesterResult> ParseSemesterAsync(string? studentId, string cookie, string language = "zh");
    Task<SemesterItem> GetThisSemesterAsync(string cookie, string language = "zh", string? studentId = null);
}

public class ScoreService(
    IHttpClientFactory httpClientFactory,
    ILogger<ScoreService> logger,
    IExamService examService,
    ICacheService cacheService,
    IScoreRepository scoreRepository,
    IScorePersistenceQueue? scorePersistenceQueue = null,
    ITestAccountResolver? testAccountResolver = null,
    ITestDataProvider? testDataProvider = null,
    IStudentRateLimitExecutor? rateLimitExecutor = null)
    : IScoreService
{
    private readonly IScorePersistenceQueue _scorePersistenceQueue =
        scorePersistenceQueue ?? NullScorePersistenceQueue.Instance;

    private readonly IStudentRateLimitExecutor _rateLimitExecutor =
        rateLimitExecutor ?? NoOpStudentRateLimitExecutor.Instance;

    public async Task<List<ScoreResponse>> GetScoresAsync(string studentId, string semester, string cookie,
        string language = "zh")
    {
        if (testAccountResolver?.IsTestAccount(cookie: cookie, studentId: studentId) == true)
        {
            logger.LogInformation("测试账号命中成绩测试数据，studentId: {StudentId}, semester: {Semester}", studentId, semester);
            return await testDataProvider!.GetScoresAsync(semester);
        }

        logger.LogInformation("开始获取考试分数");

        if (string.IsNullOrEmpty(studentId) || string.IsNullOrEmpty(cookie))
        {
            throw new ArgumentNullException(nameof(studentId));
        }

        return await cacheService.GetOrCreateAsync(
            CacheKeys.Scores(studentId, semester),
            async () =>
            {
                var split = HttpContextStudentExtensions.ParseStudentIds(studentId);

                // 使用 Task.WhenAll 并行获取所有学生的成绩，解决 N+1 问题
                var tasks = split.Select((s, index) => GetScoreResponseWithIndex(s, semester, cookie, language, index))
                    .ToArray();
                var allResults = await Task.WhenAll(tasks).ConfigureAwait(false);

                // 合并结果
                return allResults.SelectMany(r => r).ToList();
            },
            TimeSpan.FromHours(1));
    }

    public async Task<List<SemesterScores>> GetConfirmedScoresAsync(string studentId, string cookie, DateTime deadline)
    {
        var testAccount = testAccountResolver?.IsTestAccount(cookie: cookie, studentId: studentId) == true;
        var semesters = (await ParseSemesterAsync(studentId, cookie)).Data.OfType<SemesterItem>().ToList();
        if (semesters.Count == 0) throw new InvalidDataException("无法识别学期列表");

        var ids = HttpContextStudentExtensions.ParseStudentIds(studentId).ToArray();
        var result = new List<SemesterScores>();
        foreach (var semester in semesters)
        {
            List<ScoreResponse> scores;
            if (testAccount)
            {
                scores = await testDataProvider!.GetScoresAsync(semester.Value);
            }
            else
            {
                var key = CacheKeys.Scores(studentId, semester.Value);
                // 普通查询会把抓取失败缓存成空列表，所以只信任非空的缓存。
                var cached = await cacheService.GetAsync<List<ScoreResponse>>(key);
                scores = cached is { Count: > 0 } ? cached : [];
                if (scores.Count == 0)
                {
                    // 逐个请求，避免一次同步占满学校的请求额度。
                    for (var index = 0; index < ids.Length; index++)
                    {
                        if (DateTime.UtcNow >= deadline) throw new TimeoutException("成绩尚未抓取完整");
                        scores.AddRange(await GetScoreResponseWithIndex(ids[index], semester.Value, cookie, "zh", index, strict: true));
                    }
                    if (scores.Count > 0) await cacheService.SetAsync(key, scores, TimeSpan.FromHours(1));
                }
            }
            if (scores.Count > 0) result.Add(new SemesterScores(semester.Text, scores));
        }
        return result;
    }

    /// <summary>
    /// 获取成绩并标记是否为辅修
    /// </summary>
    private async Task<List<ScoreResponse>> GetScoreResponseWithIndex(string studentId, string semester, string cookie,
        string language, int index, bool strict = false)
    {
        var scoreResponse = await GetScoreResponse(studentId, semester, cookie, language, strict).ConfigureAwait(false);
        var scoreResponses = scoreResponse.ToList();

        // 非第一个学号的成绩标记为辅修
        if (index != 0)
        {
            foreach (var t in scoreResponses)
            {
                t.IsMinor = true;
            }
        }

        return scoreResponses;
    }

    public async Task<SemesterResult> ParseSemesterAsync(string? studentId, string cookie, string language = "zh")
    {
        if (testAccountResolver?.IsTestAccount(cookie: cookie, studentId: studentId) == true)
        {
            logger.LogInformation("测试账号命中学期列表测试数据，studentId: {StudentId}", studentId);
            return await testDataProvider!.GetSemesterResultAsync();
        }

        logger.LogInformation("开始解析学期数据");

        return await cacheService.GetOrCreateAsync(
            CacheKeys.SemesterResult(studentId),
            async () =>
            {
                return await _rateLimitExecutor.ExecuteAsync(
                    HttpContextStudentExtensions.ParseStudentIds(studentId),
                    async () =>
                    {
                        using var client = httpClientFactory.CreateClient();
                        client.ConfigureForEduSystem(cookie, HttpTimeouts.EduSystem);

                        var url = "https://swjw.xauat.edu.cn/student/for-std/grade/sheet";
                        if (!string.IsNullOrEmpty(studentId))
                        {
                            var split = HttpContextStudentExtensions.ParseStudentIds(studentId);
                            var firstId = split.FirstOrDefault();
                            url += $"/semester-index/{firstId}";
                        }

                        using var response = await client.GetAsync(url).ConfigureAwait(false);
                        response.ThrowIfRateLimited();
                        response.EnsureSuccessStatusCode();
                        var html = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

                        html.ThrowIfAuthOrRateLimited();

                        var result = new SemesterResult();
                        result.Parse(html);
                        return result;
                    });
            },
            TimeSpan.FromHours(1));
    }

    public async Task<SemesterItem> GetThisSemesterAsync(string cookie, string language = "zh",
        string? studentId = null)
    {
        return await _rateLimitExecutor.ExecuteAsync(
            HttpContextStudentExtensions.ParseStudentIds(studentId),
            () => examService.GetThisSemester(cookie, language));
    }

    private async Task<IEnumerable<ScoreResponse>> GetScoreResponse(string studentId, string semester, string cookie,
        string language, bool strict)
    {
        // 判断是否为当前学期
        var thisSemester = await _rateLimitExecutor.ExecuteAsync(
            [studentId],
            () => examService.GetThisSemester(cookie, language)).ConfigureAwait(false);
        var isCurrentSemester = thisSemester != null! && thisSemester.Value == semester;

        if (!isCurrentSemester && thisSemester != null)
        {
            if (int.TryParse(semester, out var theSemesterInt) &&
                int.TryParse(thisSemester.Value, out var thisSemesterInt))
            {
                isCurrentSemester = Math.Abs(thisSemesterInt - theSemesterInt) <= 60;
            }
        }

        if (!isCurrentSemester)
        {
            // 从数据库查询
            var dbScores = await scoreRepository.GetByUserIdAsync(studentId).ConfigureAwait(false);
            dbScores = dbScores.Where(s => s.Semester == semester);

            // 如果数据库中有数据，直接返回
            var enumerable = dbScores as ScoreResponse[] ?? dbScores.ToArray();
            var scoreResponses = dbScores as ScoreResponse[] ?? enumerable.ToArray();
            if (scoreResponses.Length != 0)
            {
                return scoreResponses;
            }
        }

        var crawledScores = await CrawlScores(studentId, semester, cookie, language, strict).ConfigureAwait(false);
        var scoresToSave = crawledScores.Select(score =>
        {
            // 为每个成绩项生成唯一键值
            score.Key = $"{studentId}_{semester}_{score.LessonCode}_{score.Name}".GetHashCode().ToString();
            // 设置外键关联
            score.UserId = studentId;
            score.Semester = semester;
            return score;
        }).ToList();

        if (isCurrentSemester)
        {
            return crawledScores;
        }

        try
        {
            await _scorePersistenceQueue
                .QueueAsync(new ScoreCrawledEvent(scoresToSave))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "发布成绩持久化事件时出错");
            // 即使入队失败也返回爬取的数据
        }

        return crawledScores;
    }

    private async Task<List<ScoreResponse>> CrawlScores(string studentId, string semester, string cookie,
        string language, bool strict)
    {
        using var client = httpClientFactory.CreateClient();
        client.ConfigureForEduSystem(cookie, HttpTimeouts.EduSystem);

        return await _rateLimitExecutor.ExecuteAsync([studentId], async () =>
        {
            using var response = await client.GetAsync(
                    $"https://swjw.xauat.edu.cn/student/for-std/grade/sheet/info/{studentId}?semester={semester}")
                .ConfigureAwait(false);

            response.ThrowIfRateLimited();
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("获取成绩数据失败，HTTP状态码: {StatusCode}", response.StatusCode);
                return strict ? throw new HttpRequestException($"获取成绩数据失败，状态码: {response.StatusCode}") : [];
            }

            var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            content.ThrowIfRateLimited();

            if (content.StartsWith('<'))
            {
                logger.LogWarning("获取成绩数据失败，返回了HTML内容而非JSON，可能Cookie已过期");
                if (content.Contains("登入页面")) throw new Exceptions.UnAuthenticationError();
                return strict ? throw new InvalidDataException("成绩接口返回了网页") : [];
            }

            JObject json;
            try
            {
                json = JObject.Parse(content);
            }
            catch (JsonReaderException ex)
            {
                logger.LogError(ex, "解析成绩JSON数据失败，原始内容: {Content}", content);
                return strict ? throw new InvalidDataException("无法解析成绩数据", ex) : [];
            }

            if (strict)
            {
                if (json["semesterId2studentGrades"] is not JObject grades) throw new InvalidDataException("成绩数据缺少学期信息");
                if (grades[semester] is not JArray) return [];
            }

            var list = (json["semesterId2studentGrades"]?[semester]!).Select(item =>
            {
                var gradeDetail = string.Join("; ",
                    Regex.Matches(item["gradeDetail"]!.ToString(), @"<span[^>]*>([^<]+)<\/span>")
                        .Select(m => m.Groups[1].Value.Trim()));

                return new ScoreResponse()
                {
                    Name = Truncate(item["course"]!["nameZh"]!.ToString(), 256),
                    Credit = item["course"]!["credits"]!.ToString(),
                    LessonCode = item["lessonCode"]!.ToString(),
                    LessonName = Truncate(item["lessonNameZh"]!.ToString(), 256),
                    Grade = Truncate(item["gaGrade"]!.ToString(), 256),
                    Gpa = item["gp"]!.ToString(),
                    GradeDetail = Truncate(gradeDetail, 512),
                };
            }).ToList();

            return list;
        });
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength];
    }
}