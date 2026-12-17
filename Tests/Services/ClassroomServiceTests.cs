using System.Net;
using System.Text;
using System.Text.Json;
using EduApi.Data.Models;
using Moq;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Services;

namespace XAUAT.EduApi.Tests.Services;

public class ClassroomServiceTests
{
    private const string Cookie = "__pstsid__=secret";

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (request.Content is not null)
            {
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }

            return respond(request);
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Html(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/html") };

    private static ClassroomService Create(Handler handler, IStudentRateLimitExecutor? rateLimit = null)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(ClassroomService.ClientName))
            .Returns(() => new HttpClient(handler, false));
        return new ClassroomService(factory.Object, rateLimit ?? NoOpStudentRateLimitExecutor.Instance);
    }

    [Fact]
    public async Task GetFilters_ReturnsStaticOptionsAndCampusData()
    {
        var handler = new Handler(request =>
            request.RequestUri!.AbsolutePath.Contains("get-unit-campus", StringComparison.Ordinal)
                ? Json("""[{"time":"08:00-08:50","name":"第一节","value":"1","dayPart":"MORNING"},{"time":"08:50-09:40","value":"2","nameZh":"第二节"}]""")
                : Json("""[{"id":78,"nameZh":"5号公寓","code":"5号公寓","enabled":true},{"id":58,"code":"主楼"}]"""));

        var filters = await Create(handler).GetFiltersAsync(2, Cookie, null, default);

        Assert.Equal(4, filters.Campuses.Count);
        Assert.Contains(filters.Campuses, campus => campus is { Id: 2, Name: "雁塔校区" });
        Assert.Contains(filters.RoomTypes, type => type is { Id: 28, Name: "设计室" });

        Assert.Equal(2, filters.Units.Count);
        Assert.Equal(new ClassroomUnit { Value = "1", Name = "第一节", Time = "08:00-08:50", DayPart = "MORNING" },
            filters.Units[0], new ClassroomUnitComparer());
        Assert.Equal("2", filters.Units[1].Value);
        Assert.Equal("第二节", filters.Units[1].Name);

        Assert.Equal(2, filters.Buildings.Count);
        Assert.Equal(78, filters.Buildings[0].Id);
        Assert.Equal("5号公寓", filters.Buildings[0].Name);
        Assert.Equal(58, filters.Buildings[1].Id);
        Assert.Equal("主楼", filters.Buildings[1].Name);

        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal(Cookie, request.Headers.GetValues("Cookie").Single());
            Assert.Equal("https://swjw.xauat.edu.cn", request.Headers.GetValues("Origin").Single());
            Assert.Equal("https://swjw.xauat.edu.cn/student/for-std/room-free",
                request.Headers.GetValues("Referer").Single());
            Assert.Equal("XMLHttpRequest", request.Headers.GetValues("X-Requested-With").Single());
        });

        var unitRequest = handler.Requests.Single(request =>
            request.RequestUri!.AbsolutePath.Contains("get-unit-campus", StringComparison.Ordinal));
        Assert.Equal("/student/ws/room-borrow/get-unit-campus", unitRequest.RequestUri!.AbsolutePath);
        Assert.Equal("?campusId=2", unitRequest.RequestUri!.Query);

        var buildingRequest = handler.Requests.Single(request =>
            request.RequestUri!.AbsolutePath.Contains("get-buildings", StringComparison.Ordinal));
        Assert.Equal("/student/ws/room/get-buildings", buildingRequest.RequestUri!.AbsolutePath);
        Assert.Equal("?campusId=2&hasDataPermission=false", buildingRequest.RequestUri!.Query);
    }

    [Fact]
    public async Task QueryFreeRooms_PostsUpstreamPayloadAndFlattensRooms()
    {
        var handler = new Handler(_ => Json("""
            {"roomList":[{"id":1281,"nameZh":"主楼307","code":"04093",
              "building":{"id":58,"nameZh":"主楼","campus":{"id":2,"nameZh":"雁塔校区"}},
              "roomType":{"id":28,"nameZh":"设计室"},"floor":3,"seatsForLesson":11,"remark":null}]}
            """));

        var rooms = await Create(handler).QueryFreeRoomsAsync(
            new FreeRoomQueryRequest
            {
                CampusId = 2,
                BuildingId = 0,
                RoomTypeId = 0,
                Date = "2026-12-01",
                Units = ["1", "2"],
                MinSeats = 20,
            },
            Cookie,
            null,
            default);

        var room = Assert.Single(rooms);
        Assert.Equal(1281, room.Id);
        Assert.Equal("主楼307", room.Name);
        Assert.Equal("主楼", room.BuildingName);
        Assert.Equal("雁塔校区", room.CampusName);
        Assert.Equal("设计室", room.RoomTypeName);
        Assert.Equal(3, room.Floor);
        Assert.Equal(11, room.Seats);
        Assert.Equal("", room.Remark);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://swjw.xauat.edu.cn/student/ws/room-borrow/free-list",
            request.RequestUri!.ToString());
        Assert.Equal(Cookie, request.Headers.GetValues("Cookie").Single());
        Assert.Equal("XMLHttpRequest", request.Headers.GetValues("X-Requested-With").Single());

        using var document = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var root = document.RootElement;
        Assert.Equal("", root.GetProperty("buildingId").GetString());
        Assert.Equal("2", root.GetProperty("campusId").GetString());
        Assert.Equal("", root.GetProperty("roomId").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("roomType").ValueKind);
        Assert.Equal("20", root.GetProperty("seatsForLessonGte").GetString());
        Assert.False(root.GetProperty("hasDataPermission").GetBoolean());
        Assert.False(root.TryGetProperty("weeks", out _));

        var cmd = root.GetProperty("dateTimeSegmentCmd");
        Assert.Equal("2026-12-01", cmd.GetProperty("startDateTime").GetString());
        Assert.Equal("2026-12-01", cmd.GetProperty("endDateTime").GetString());
        Assert.Equal("", cmd.GetProperty("startTime").GetString());
        Assert.Equal("", cmd.GetProperty("endTime").GetString());
        Assert.Equal(0, cmd.GetProperty("weekdays").GetArrayLength());
        Assert.Equal(["1", "2"],
            cmd.GetProperty("units").EnumerateArray().Select(item => item.GetString() ?? "").ToArray());
    }

    [Fact]
    public async Task QueryFreeRooms_SendsSelectedBuildingRoomTypeAndNoMinSeats()
    {
        var handler = new Handler(_ => Json("""{"roomList":[]}"""));

        await Create(handler).QueryFreeRoomsAsync(
            new FreeRoomQueryRequest
            {
                CampusId = 2,
                BuildingId = 58,
                RoomTypeId = 20,
                Date = "2026-12-01",
                Units = ["3"],
            },
            Cookie,
            null,
            default);

        using var document = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var root = document.RootElement;
        Assert.Equal("58", root.GetProperty("buildingId").GetString());
        Assert.Equal(20, root.GetProperty("roomType").GetInt32());
        Assert.Equal("", root.GetProperty("seatsForLessonGte").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task AuthFailureStatus_ThrowsUnAuthenticationError(HttpStatusCode status)
    {
        var handler = new Handler(_ => new HttpResponseMessage(status));

        await Assert.ThrowsAsync<UnAuthenticationError>(() =>
            Create(handler).GetFiltersAsync(2, Cookie, null, default));
    }

    [Fact]
    public async Task RedirectOnFreeRooms_ThrowsUnAuthenticationError()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.Found));

        await Assert.ThrowsAsync<UnAuthenticationError>(() =>
            Create(handler).QueryFreeRoomsAsync(
                new FreeRoomQueryRequest
                {
                    CampusId = 2,
                    Date = "2026-12-01",
                    Units = ["1"],
                },
                Cookie,
                null,
                default));
    }

    [Fact]
    public async Task LoginHtml_ThrowsUnAuthenticationError()
    {
        var handler = new Handler(_ => Html(
            """<!DOCTYPE html><html><body><form action="https://authserver.xauat.edu.cn/authserver/login"></form></body></html>"""));

        await Assert.ThrowsAsync<UnAuthenticationError>(() =>
            Create(handler).GetFiltersAsync(2, Cookie, null, default));
    }

    [Fact]
    public async Task LoginPageMarker_ThrowsUnAuthenticationError()
    {
        var handler = new Handler(_ => Html("""<html><body>登入页面</body></html>"""));

        await Assert.ThrowsAsync<UnAuthenticationError>(() =>
            Create(handler).GetFiltersAsync(2, Cookie, null, default));
    }

    [Fact]
    public async Task UpstreamRateLimitPage_ThrowsRateLimitException()
    {
        var handler = new Handler(_ => Html("""<html><body>系统限流中</body></html>"""));

        await Assert.ThrowsAsync<RateLimitException>(() =>
            Create(handler).GetFiltersAsync(2, Cookie, null, default));
    }

    [Fact]
    public async Task UpstreamTooManyRequests_ThrowsRateLimitException()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));

        await Assert.ThrowsAsync<RateLimitException>(() =>
            Create(handler).GetFiltersAsync(2, Cookie, null, default));
    }

    [Fact]
    public async Task InvalidJson_ThrowsHttpRequestException()
    {
        var handler = new Handler(_ => Json("not json"));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Create(handler).GetFiltersAsync(2, Cookie, null, default));
    }

    [Fact]
    public async Task NonArrayUnitsResponse_ThrowsHttpRequestException()
    {
        var handler = new Handler(_ => Json("""{"data":[]}"""));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Create(handler).GetFiltersAsync(2, Cookie, null, default));
    }

    [Fact]
    public async Task MissingRoomList_ReturnsEmptyList()
    {
        var handler = new Handler(_ => Json("""{"foo":1}"""));

        var rooms = await Create(handler).QueryFreeRoomsAsync(
            new FreeRoomQueryRequest { CampusId = 2, Date = "2026-12-01", Units = ["1"] },
            Cookie,
            null,
            default);

        Assert.Empty(rooms);
    }

    [Fact]
    public async Task NonArrayRoomList_ThrowsHttpRequestException()
    {
        var handler = new Handler(_ => Json("""{"roomList":{}}"""));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Create(handler).QueryFreeRoomsAsync(
                new FreeRoomQueryRequest { CampusId = 2, Date = "2026-12-01", Units = ["1"] },
                Cookie,
                null,
                default));
    }

    [Fact]
    public async Task EmptyCookie_ThrowsUnAuthenticationError()
    {
        var handler = new Handler(_ => throw new InvalidOperationException("should not call upstream"));

        await Assert.ThrowsAsync<UnAuthenticationError>(() =>
            Create(handler).GetFiltersAsync(2, "", null, default));
        await Assert.ThrowsAsync<UnAuthenticationError>(() =>
            Create(handler).QueryFreeRoomsAsync(
                new FreeRoomQueryRequest { CampusId = 2, Date = "2026-12-01", Units = ["1"] },
                "",
                null,
                default));
    }

    [Fact]
    public async Task InvalidCampusId_ThrowsArgumentException()
    {
        var handler = new Handler(_ => throw new InvalidOperationException("should not call upstream"));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            Create(handler).GetFiltersAsync(0, Cookie, null, default));
    }

    public static TheoryData<FreeRoomQueryRequest> InvalidQueries => new()
    {
        new FreeRoomQueryRequest { CampusId = 0, Date = "2026-12-01", Units = ["1"] },
        new FreeRoomQueryRequest { CampusId = 2, Date = "2026/12/01", Units = ["1"] },
        new FreeRoomQueryRequest { CampusId = 2, Date = "", Units = ["1"] },
        new FreeRoomQueryRequest { CampusId = 2, Date = "2026-12-01", Units = [] },
        new FreeRoomQueryRequest { CampusId = 2, Date = "2026-12-01", Units = ["a"] },
        new FreeRoomQueryRequest { CampusId = 2, BuildingId = -1, Date = "2026-12-01", Units = ["1"] },
        new FreeRoomQueryRequest { CampusId = 2, RoomTypeId = -1, Date = "2026-12-01", Units = ["1"] },
        new FreeRoomQueryRequest { CampusId = 2, MinSeats = -1, Date = "2026-12-01", Units = ["1"] },
    };

    [Theory]
    [MemberData(nameof(InvalidQueries))]
    public async Task InvalidQuery_ThrowsArgumentException(FreeRoomQueryRequest query)
    {
        var handler = new Handler(_ => throw new InvalidOperationException("should not call upstream"));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            Create(handler).QueryFreeRoomsAsync(query, Cookie, null, default));
    }

    private sealed class ClassroomUnitComparer : IEqualityComparer<ClassroomUnit>
    {
        public bool Equals(ClassroomUnit? x, ClassroomUnit? y) =>
            x is not null && y is not null &&
            x.Value == y.Value && x.Name == y.Name && x.Time == y.Time && x.DayPart == y.DayPart;

        public int GetHashCode(ClassroomUnit obj) => HashCode.Combine(obj.Value, obj.Name, obj.Time, obj.DayPart);
    }
}
