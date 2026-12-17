using EduApi.Data.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using XAUAT.EduApi.Controllers.V1;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Localization;

namespace XAUAT.EduApi.Tests.Controllers;

/// <summary>
/// 空教室端点的状态码 / 错误形状映射。沿用仓库既有的"直接 new 控制器调 action"风格。
/// </summary>
public class ClassroomControllerTests
{
    private const string Cookie = "__pstsid__=secret";
    private static readonly ILanguageResolver LanguageResolver = new HeaderLanguageResolver();
    private static readonly IApiMessageLocalizer MessageLocalizer = new ApiMessageLocalizer();

    private static ClassroomController CreateController(Mock<IClassroomService> service)
    {
        var controller = new ClassroomController(
            service.Object,
            Mock.Of<ILogger<ClassroomController>>(),
            LanguageResolver,
            MessageLocalizer)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Headers["xauat"] = Cookie;
        return controller;
    }

    [Fact]
    public async Task GetFilters_ShouldReturnEnvelopeData()
    {
        var service = new Mock<IClassroomService>();
        service.Setup(s => s.GetFiltersAsync(2, Cookie, It.IsAny<IEnumerable<string?>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClassroomFiltersResponse
            {
                Campuses = [new ClassroomOption { Id = 2, Name = "雁塔校区" }],
                RoomTypes = [new ClassroomOption { Id = 28, Name = "设计室" }],
                Units = [new ClassroomUnit { Value = "1", Name = "第一节", Time = "08:00-08:50", DayPart = "MORNING" }],
                Buildings = [new ClassroomOption { Id = 58, Name = "主楼" }],
            });

        var result = await CreateController(service).GetFilters(2, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var payload = Assert.IsType<ApiResponse<ClassroomFiltersResponse>>(ok.Value);
        Assert.Equal(ApiCodes.Success, payload.Code);
        Assert.Equal("雁塔校区", payload.Data!.Campuses.Single().Name);
        Assert.Equal("主楼", payload.Data.Buildings.Single().Name);
        Assert.Equal("第一节", payload.Data.Units.Single().Name);
        Assert.Equal("设计室", payload.Data.RoomTypes.Single().Name);
    }

    [Fact]
    public async Task GetFilters_ShouldReturn400_WhenParametersInvalid()
    {
        var service = new Mock<IClassroomService>();
        service.Setup(s => s.GetFiltersAsync(It.IsAny<int>(), It.IsAny<string>(),
                It.IsAny<IEnumerable<string?>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException("campusId 必须为正整数"));

        var result = await CreateController(service).GetFilters(0, CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var payload = Assert.IsType<ApiResponse<object?>>(badRequest.Value);
        Assert.Equal(ApiCodes.ParamError, payload.Code);
        Assert.Equal("campusId 必须为正整数", payload.Message);
    }

    [Fact]
    public async Task GetFilters_ShouldReturn401_WhenUnauthenticated()
    {
        var service = new Mock<IClassroomService>();
        service.Setup(s => s.GetFiltersAsync(It.IsAny<int>(), It.IsAny<string>(),
                It.IsAny<IEnumerable<string?>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnAuthenticationError());

        var result = await CreateController(service).GetFilters(2, CancellationToken.None);

        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        var payload = Assert.IsType<ApiResponse<object?>>(unauthorized.Value);
        Assert.Equal(ApiCodes.AuthFailed, payload.Code);
        Assert.Equal(MessageLocalizer.Get("zh", ApiMessageKey.AuthenticationFailed), payload.Message);
    }

    [Fact]
    public async Task GetFilters_ShouldReturn429WithRetryAfter_WhenRateLimited()
    {
        var service = new Mock<IClassroomService>();
        service.Setup(s => s.GetFiltersAsync(It.IsAny<int>(), It.IsAny<string>(),
                It.IsAny<IEnumerable<string?>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RateLimitException());

        var controller = CreateController(service);
        var result = await controller.GetFilters(2, CancellationToken.None);

        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status429TooManyRequests, objectResult.StatusCode);
        var payload = Assert.IsType<ApiResponse<object?>>(objectResult.Value);
        Assert.Equal(ApiCodes.RateLimited, payload.Code);
        Assert.Equal(MessageLocalizer.Get("zh", ApiMessageKey.EduSystemRateLimited), payload.Message);
        Assert.Equal("60", controller.Response.Headers.RetryAfter.ToString());
    }

    [Fact]
    public async Task GetFilters_ShouldReturn429_WhenStudentCooldown()
    {
        var service = new Mock<IClassroomService>();
        service.Setup(s => s.GetFiltersAsync(It.IsAny<int>(), It.IsAny<string>(),
                It.IsAny<IEnumerable<string?>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StudentCooldownException("20230001", DateTimeOffset.UtcNow.AddMinutes(5)));

        var result = await CreateController(service).GetFilters(2, CancellationToken.None);

        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status429TooManyRequests, objectResult.StatusCode);
        var payload = Assert.IsType<ApiResponse<object?>>(objectResult.Value);
        Assert.Equal(ApiCodes.RateLimited, payload.Code);
    }

    [Fact]
    public async Task GetFilters_ShouldReturn502_WhenUpstreamFails()
    {
        var service = new Mock<IClassroomService>();
        service.Setup(s => s.GetFiltersAsync(It.IsAny<int>(), It.IsAny<string>(),
                It.IsAny<IEnumerable<string?>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));

        var result = await CreateController(service).GetFilters(2, CancellationToken.None);

        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status502BadGateway, objectResult.StatusCode);
        var payload = Assert.IsType<ApiResponse<object?>>(objectResult.Value);
        Assert.Equal(ApiCodes.UpstreamError, payload.Code);
    }

    [Fact]
    public async Task GetFilters_ShouldReturn500_OnUnexpectedError()
    {
        var service = new Mock<IClassroomService>();
        service.Setup(s => s.GetFiltersAsync(It.IsAny<int>(), It.IsAny<string>(),
                It.IsAny<IEnumerable<string?>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        var result = await CreateController(service).GetFilters(2, CancellationToken.None);

        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status500InternalServerError, objectResult.StatusCode);
        var payload = Assert.IsType<ApiResponse<object?>>(objectResult.Value);
        Assert.Equal(ApiCodes.InternalError, payload.Code);
    }

    [Fact]
    public async Task QueryFreeRooms_ShouldReturn400_WhenBodyMissing()
    {
        var service = new Mock<IClassroomService>();
        var result = await CreateController(service).QueryFreeRooms(null, CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var payload = Assert.IsType<ApiResponse<object?>>(badRequest.Value);
        Assert.Equal(ApiCodes.ParamError, payload.Code);
        service.Verify(s => s.QueryFreeRoomsAsync(
            It.IsAny<FreeRoomQueryRequest>(), It.IsAny<string>(),
            It.IsAny<IEnumerable<string?>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task QueryFreeRooms_ShouldReturnEnvelopeList()
    {
        var request = new FreeRoomQueryRequest
        {
            CampusId = 2,
            Date = "2026-12-01",
            Units = ["1", "2"],
        };
        var service = new Mock<IClassroomService>();
        service.Setup(s => s.QueryFreeRoomsAsync(request, Cookie, It.IsAny<IEnumerable<string?>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new FreeRoom { Id = 1281, Name = "主楼307", BuildingName = "主楼", Seats = 11 }]);

        var result = await CreateController(service).QueryFreeRooms(request, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var payload = Assert.IsType<ApiResponse<List<FreeRoom>>>(ok.Value);
        Assert.Equal(ApiCodes.Success, payload.Code);
        Assert.Equal(1, payload.Total);
        Assert.Equal("主楼307", payload.Data!.Single().Name);
    }

    [Fact]
    public async Task QueryFreeRooms_ShouldReturn401_WhenUnauthenticated()
    {
        var request = new FreeRoomQueryRequest { CampusId = 2, Date = "2026-12-01", Units = ["1"] };
        var service = new Mock<IClassroomService>();
        service.Setup(s => s.QueryFreeRoomsAsync(It.IsAny<FreeRoomQueryRequest>(), It.IsAny<string>(),
                It.IsAny<IEnumerable<string?>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnAuthenticationError());

        var result = await CreateController(service).QueryFreeRooms(request, CancellationToken.None);

        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        var payload = Assert.IsType<ApiResponse<object?>>(unauthorized.Value);
        Assert.Equal(ApiCodes.AuthFailed, payload.Code);
    }

    [Fact]
    public async Task QueryFreeRooms_ShouldReturn400_WhenParametersInvalid()
    {
        var request = new FreeRoomQueryRequest { CampusId = 2, Date = "bad", Units = ["1"] };
        var service = new Mock<IClassroomService>();
        service.Setup(s => s.QueryFreeRoomsAsync(It.IsAny<FreeRoomQueryRequest>(), It.IsAny<string>(),
                It.IsAny<IEnumerable<string?>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException("date 必须为 yyyy-MM-dd 格式"));

        var result = await CreateController(service).QueryFreeRooms(request, CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var payload = Assert.IsType<ApiResponse<object?>>(badRequest.Value);
        Assert.Equal(ApiCodes.ParamError, payload.Code);
    }
}
