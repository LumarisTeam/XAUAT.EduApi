using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using EduApi.Data.Models;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Interfaces;

namespace XAUAT.EduApi.Services;

/// <summary>
/// 教务系统「空闲教室查询」（room-free）上游抓取。
/// 上游接口不在 <c>xauatapi</c> 代理里，由本服务直接请求 swjw 并转换成对外契约。
/// </summary>
public sealed class ClassroomService(IHttpClientFactory clients, IStudentRateLimitExecutor? rateLimit = null)
    : IClassroomService
{
    public const string ClientName = "Classroom";

    private const string Origin = "https://swjw.xauat.edu.cn";
    private const string BaseUrl = Origin + "/student";
    private const string Referer = BaseUrl + "/for-std/room-free";

    private readonly IStudentRateLimitExecutor _rateLimit =
        rateLimit ?? NoOpStudentRateLimitExecutor.Instance;

    /// <summary>网页源码里写死的校区列表。</summary>
    private static readonly List<ClassroomOption> Campuses =
    [
        new() { Id = 1, Name = "默认校区" },
        new() { Id = 2, Name = "雁塔校区" },
        new() { Id = 3, Name = "东校区" },
        new() { Id = 4, Name = "草堂校区" },
    ];

    /// <summary>网页源码里写死的教室类型列表。</summary>
    private static readonly List<ClassroomOption> RoomTypes =
    [
        new() { Id = 2, Name = "机房" },
        new() { Id = 3, Name = "考研自习室" },
        new() { Id = 4, Name = "舞蹈教室" },
        new() { Id = 5, Name = "编导教室" },
        new() { Id = 6, Name = "工程训练中心" },
        new() { Id = 8, Name = "体育场" },
        new() { Id = 9, Name = "通宵自习室" },
        new() { Id = 10, Name = "校内" },
        new() { Id = 11, Name = "美术教室" },
        new() { Id = 12, Name = "听力教室" },
        new() { Id = 13, Name = "网球场" },
        new() { Id = 14, Name = "制图教室" },
        new() { Id = 15, Name = "多媒体教室" },
        new() { Id = 16, Name = "排球场" },
        new() { Id = 17, Name = "办公室" },
        new() { Id = 18, Name = "绘画教室" },
        new() { Id = 19, Name = "篮球场" },
        new() { Id = 20, Name = "普通教室" },
        new() { Id = 21, Name = "实验室" },
        new() { Id = 22, Name = "体育馆" },
        new() { Id = 24, Name = "足球场" },
        new() { Id = 25, Name = "雕塑教室" },
        new() { Id = 26, Name = "雕塑实验室" },
        new() { Id = 27, Name = "泥塑教室" },
        new() { Id = 28, Name = "设计室" },
        new() { Id = 29, Name = "校外" },
        new() { Id = 30, Name = "智慧教室" },
    ];

    public async Task<ClassroomFiltersResponse> GetFiltersAsync(
        int campusId,
        string cookie,
        IEnumerable<string?>? requestStudentIds,
        CancellationToken cancellationToken)
    {
        if (campusId <= 0)
        {
            throw new ArgumentException("campusId 必须为正整数");
        }

        if (string.IsNullOrWhiteSpace(cookie))
        {
            throw new UnAuthenticationError();
        }

        return await _rateLimit.ExecuteAsync(requestStudentIds ?? [], async () =>
        {
            var units = await GetListAsync(
                $"{BaseUrl}/ws/room-borrow/get-unit-campus?campusId={campusId}",
                cookie,
                row => new ClassroomUnit
                {
                    Value = Text(row, "value"),
                    Name = Text(row, "name", "nameZh"),
                    Time = Text(row, "time"),
                    DayPart = Text(row, "dayPart"),
                },
                cancellationToken);
            var buildings = await GetListAsync(
                $"{BaseUrl}/ws/room/get-buildings?campusId={campusId}&hasDataPermission=false",
                cookie,
                row => new ClassroomOption
                {
                    Id = Number(row["id"]) ?? 0,
                    Name = NameOf(row),
                },
                cancellationToken);

            return new ClassroomFiltersResponse
            {
                Campuses = Campuses.Select(Clone).ToList(),
                RoomTypes = RoomTypes.Select(Clone).ToList(),
                Units = units,
                Buildings = buildings,
            };
        });
    }

    public async Task<List<FreeRoom>> QueryFreeRoomsAsync(
        FreeRoomQueryRequest query,
        string cookie,
        IEnumerable<string?>? requestStudentIds,
        CancellationToken cancellationToken)
    {
        ValidateQuery(query);

        if (string.IsNullOrWhiteSpace(cookie))
        {
            throw new UnAuthenticationError();
        }

        return await _rateLimit.ExecuteAsync(requestStudentIds ?? [], async () =>
        {
            var payload = new Dictionary<string, object?>
            {
                ["buildingId"] = query.BuildingId == 0
                    ? ""
                    : query.BuildingId.ToString(CultureInfo.InvariantCulture),
                ["campusId"] = query.CampusId.ToString(CultureInfo.InvariantCulture),
                ["roomId"] = "",
                ["dateTimeSegmentCmd"] = new Dictionary<string, object?>
                {
                    ["startDateTime"] = query.Date,
                    ["endDateTime"] = query.Date,
                    ["startTime"] = "",
                    ["endTime"] = "",
                    ["weekdays"] = Array.Empty<string>(),
                    ["units"] = query.Units,
                },
                ["roomType"] = query.RoomTypeId == 0 ? null : query.RoomTypeId,
                ["seatsForLessonGte"] = query.MinSeats?.ToString(CultureInfo.InvariantCulture) ?? "",
                ["hasDataPermission"] = false,
            };

            using var client = clients.CreateClient(ClientName);
            client.Timeout = HttpTimeouts.EduSystem;

            using var request = CreateRequest(
                HttpMethod.Post,
                $"{BaseUrl}/ws/room-borrow/free-list",
                cookie);
            request.Content = JsonContent.Create(payload);

            using var response = await EduSystemThrottler.ThrottleAsync(
                () => client.SendAsync(request, cancellationToken),
                cancellationToken);
            var content = await ReadJsonContentAsync(response, cancellationToken);

            var root = ParseNode(content);
            if (root is not JsonObject obj)
            {
                throw new HttpRequestException("空教室数据格式错误");
            }

            var roomList = obj["roomList"];
            if (roomList is null)
            {
                if (!obj.ContainsKey("roomList"))
                {
                    return [];
                }

                throw new HttpRequestException("空教室数据格式错误");
            }

            if (roomList is not JsonArray rooms)
            {
                throw new HttpRequestException("空教室数据格式错误");
            }

            return rooms.OfType<JsonObject>().Select(MapRoom).ToList();
        });
    }

    private static void ValidateQuery(FreeRoomQueryRequest query)
    {
        if (query.CampusId <= 0)
        {
            throw new ArgumentException("campusId 必须为正整数");
        }

        if (query.BuildingId < 0)
        {
            throw new ArgumentException("buildingId 不能为负数");
        }

        if (query.RoomTypeId < 0)
        {
            throw new ArgumentException("roomTypeId 不能为负数");
        }

        if (query.MinSeats is < 0)
        {
            throw new ArgumentException("minSeats 不能为负数");
        }

        if (string.IsNullOrWhiteSpace(query.Date) ||
            !DateOnly.TryParseExact(
                query.Date,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out _))
        {
            throw new ArgumentException("date 必须为 yyyy-MM-dd 格式");
        }

        if (query.Units is not { Count: > 0 })
        {
            throw new ArgumentException("units 不能为空");
        }

        if (query.Units.Any(unit => string.IsNullOrWhiteSpace(unit) || !unit.All(char.IsAsciiDigit)))
        {
            throw new ArgumentException("units 必须为节次数字");
        }
    }

    private async Task<List<T>> GetListAsync<T>(
        string url,
        string cookie,
        Func<JsonObject, T> map,
        CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(ClientName);
        client.Timeout = HttpTimeouts.EduSystem;

        using var request = CreateRequest(HttpMethod.Get, url, cookie);
        using var response = await EduSystemThrottler.ThrottleAsync(
            () => client.SendAsync(request, cancellationToken),
            cancellationToken);
        var content = await ReadJsonContentAsync(response, cancellationToken);

        var root = ParseNode(content);
        if (root is not JsonArray rows)
        {
            throw new HttpRequestException("空教室数据格式错误");
        }

        return rows.OfType<JsonObject>().Select(map).ToList();
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string cookie)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.TryAddWithoutValidation("Origin", Origin);
        request.Headers.TryAddWithoutValidation("Referer", Referer);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        return request;
    }

    /// <summary>
    /// 识别未登录：handler 已关闭自动重定向，3xx 即登录跳转；401/403 以及 200 返回的
    /// 登录页 HTML 同样按认证失败处理，避免把登录页当成业务数据。
    /// </summary>
    private static async Task<string> ReadJsonContentAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        response.ThrowIfRateLimited();
        if ((int)response.StatusCode is >= 300 and < 400 ||
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new UnAuthenticationError();
        }

        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        content.ThrowIfAuthOrRateLimited();
        if (content.Contains("authserver", StringComparison.OrdinalIgnoreCase) &&
            content.Contains("<html", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnAuthenticationError();
        }

        return content;
    }

    private static JsonNode ParseNode(string content)
    {
        try
        {
            return JsonNode.Parse(content) ?? throw new JsonException();
        }
        catch (JsonException ex)
        {
            throw new HttpRequestException("空教室返回了无效的 JSON", ex);
        }
    }

    private static FreeRoom MapRoom(JsonObject row)
    {
        var building = row["building"] as JsonObject;
        var campus = building?["campus"] as JsonObject;
        var roomType = row["roomType"] as JsonObject;
        return new FreeRoom
        {
            Id = Number(row["id"]) ?? 0,
            Name = NameOf(row),
            BuildingName = NameOf(building),
            CampusName = NameOf(campus),
            RoomTypeName = NameOf(roomType),
            Floor = Number(row["floor"]) ?? 0,
            Seats = Number(row["seatsForLesson"]) ?? 0,
            Remark = Text(row, "remark"),
        };
    }

    private static ClassroomOption Clone(ClassroomOption option) =>
        new() { Id = option.Id, Name = option.Name };

    private static string NameOf(JsonObject? row)
    {
        foreach (var key in new[] { "nameZh", "name", "code" })
        {
            var value = Text(row, key);
            if (value.Length > 0)
            {
                return value;
            }
        }

        return "";
    }

    private static JsonNode? First(JsonObject? row, params string[] keys) =>
        keys.Select(key => row?[key]).FirstOrDefault(node => node is not null);

    private static string Text(JsonObject? row, params string[] keys) =>
        First(row, keys)?.ToString().Trim() ?? "";

    private static int? Number(JsonNode? node) =>
        int.TryParse(node?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
}
