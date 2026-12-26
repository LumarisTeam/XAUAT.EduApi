using Moq;
using Moq.Protected;
using Newtonsoft.Json;
using System.Net;
using XAUAT.EduApi.Services;
using XAUAT.EduApi.Caching;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace XAUAT.EduApi.Tests.Services;

public class ProgramServiceTests
{
    private readonly Mock<IHttpClientFactory> _mockHttpClientFactory;
    private readonly Mock<ICacheService> _mockCacheService;
    private readonly ProgramService _service;

    public ProgramServiceTests()
    {
        _mockHttpClientFactory = new Mock<IHttpClientFactory>();
        _mockCacheService = new Mock<ICacheService>();

        // 默认配置GetOrCreateAsync：缓存未命中时调用工厂方法
        SetupGetOrCreatePassThrough<List<PlanCourse>>();

        _service = new ProgramService(_mockHttpClientFactory.Object, _mockCacheService.Object);
    }

    private void SetupGetOrCreatePassThrough<T>()
    {
        _mockCacheService
            .Setup(m => m.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<Task<T>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<CacheLevel>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<bool>()))
            .Returns(async (string key, Func<Task<T>> factory, TimeSpan? exp, CacheLevel level, int priority, CancellationToken ct, bool isUse) =>
                await factory());
    }

    [Theory]
    [InlineData("主修", "123")]
    [InlineData("辅修", "456")]
    public async Task GetModules_ShouldFetchOnlySelectedEnrollment_WhenTwoPlansExist(string type, string expectedId)
    {
        const string index = """
            <div class="student-panel-body info-page"><dl><dt>培养类型</dt><dd>辅修</dd></dl>
            <button value="456">查看详情</button></div>
            <div class="student-panel-body info-page"><dl><dt>培养类型</dt><dd>主修</dd></dl>
            <button value="123">查看详情</button></div>
            """;
        var detail = $$$"""
            <script>var model = {'student':{'id':{{{expectedId}}},'cultivateType':{'nameZh':'{{{type}}}'}},
            'requireInfo':{'credits':39},'moduleList':[
              {'nameZh':'方向必修','requireInfo':{'credits':10},'courseList':[{'nameZh':'课程一'}]},
              {'nameZh':'方向必修','requireInfo':{'credits':5},'courseList':[{'nameZh':'课程二'}]}
            ]};</script>
            """;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsolutePath.EndsWith("/program-completion-preview")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage { Content = new StringContent(index) });
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsolutePath.EndsWith("/info/" + expectedId)),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage { Content = new StringContent(detail) });
        _mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient(handler.Object, false));

        var root = Assert.Single(await _service.GetModules("cookie", ["123"], type));
        Assert.Equal(type, root.CultivateType);
        Assert.Equal(2, root.Children.Length);
        Assert.Equal("课程二", Assert.Single(root.Children[1].Courses).Name);
    }

    [Fact]
    public async Task GetModules_ShouldKeepNestedRequirementsAndCourses_WhenRootHasNoType()
    {
        const string json = """
            <script>var model = {'student':{'id':123},'requireInfo':{'credits':170},'moduleList':[
              {'nameZh':'通识教育教学模块','requireInfo':{'credits':67,'subModuleNum':3},
               'completionSummary':{'passedCredits':68.5,'passedSubModuleNum':4},
               'finalResultType':{'$type':'ResultType','$name':'PASSED'},
               'children':[{'nameZh':'必修','requireInfo':{'credits':47.5},
                 'courseList':[{'nameZh':'数学','credits':3.5,'gp':3.2,'terms':[{'$name':'TERM_2'}],
                   'finalResultType':{'$name':'TAKING'},'systemResultType':{'$name':'UNREPAIRED'}}]}]}
            ],'outerCourseList':[{'nameZh':'课外课程','credits':1}]}; var unrelated = 1;</script>
            """;
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsolutePath.EndsWith("/program-completion-preview")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage { Content = new StringContent(json) });
        _mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient(handler.Object));

        var root = Assert.Single(await _service.GetModules("cookie", ["123"], null));
        Assert.Equal(170, root.RequiredCredits);
        var module = Assert.Single(root.Children);
        Assert.Equal("通识教育教学模块", module.Name);
        var child = Assert.Single(module.Children);
        Assert.Equal(47.5, child.RequiredCredits);
        Assert.Equal(68.5, module.PassedCredits);
        Assert.Equal("PASSED", module.Status);
        Assert.Equal(4, module.PassedSubModules);
        var course = Assert.Single(child.Courses);
        Assert.Equal("数学", course.Name);
        Assert.Equal("TAKING", course.Status);
        Assert.Equal("UNREPAIRED", course.SystemStatus);
        Assert.Equal("2", Assert.Single(course.Terms));
        Assert.Equal("3.2", course.Gp);
        Assert.Equal("课外课程", Assert.Single(root.OuterCourses).Name);
        Assert.Throws<Exceptions.UnAuthenticationError>(() => ProgramCompletionParser.Parse(json, "999"));
        Assert.Throws<InvalidDataException>(() => ProgramCompletionParser.Parse("<html></html>", "123"));
    }

    [Fact]
    public async Task GetAllTrainProgram_ShouldReturnCachedData_WhenCacheExists()
    {
        // Arrange
        var id = "123";
        var cookie = "cookie";
        var cachedData = new List<PlanCourse> { new PlanCourse { Name = "Test Course" } };

        _mockCacheService
            .Setup(m => m.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<Task<List<PlanCourse>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<CacheLevel>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(cachedData);

        // Act
        var result = await _service.GetAllTrainProgram(cookie, id);

        // Assert
        Assert.Single(result);
        Assert.Equal("Test Course", result[0].Name);
        _mockHttpClientFactory.Verify(x => x.CreateClient(It.IsAny<string>()), Times.Never);

        // Reset
        SetupGetOrCreatePassThrough<List<PlanCourse>>();
    }

    [Fact]
    public async Task GetAllTrainProgram_ShouldFetchFromApi_WhenCacheMiss()
    {
        // Arrange
        var id = "123";
        var cookie = "cookie";

        var apiResponse = new ProgramModel
        {
            Children = new List<ProgramModel>
            {
                new ProgramModel
                {
                    PlanCourses = new List<PlanCourses>
                    {
                        new PlanCourses
                        {
                            Course = new CourseItem { NameZh = "API Course" },
                            ReadableTerms = new[] { "Term1" }
                        }
                    }
                }
            }
        };
        var apiJson = JsonSerializer.Serialize(apiResponse);

        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock
           .Protected()
           .Setup<Task<HttpResponseMessage>>(
              "SendAsync",
              ItExpr.IsAny<HttpRequestMessage>(),
              ItExpr.IsAny<CancellationToken>()
           )
           .ReturnsAsync(new HttpResponseMessage
           {
               StatusCode = HttpStatusCode.OK,
               Content = new StringContent(apiJson)
           });

        var client = new HttpClient(handlerMock.Object);
        _mockHttpClientFactory.Setup(_ => _.CreateClient(It.IsAny<string>())).Returns(client);

        // Act
        var result = await _service.GetAllTrainProgram(cookie, id);

        // Assert
        Assert.Single(result);
        Assert.Equal("API Course", result[0].Name);
    }

    [Fact]
    public async Task GetAllTrainProgram_ShouldThrowUnAuthenticationError_WhenSessionExpired()
    {
        // Arrange
        var id = "123";
        var cookie = "cookie";

        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock
           .Protected()
           .Setup<Task<HttpResponseMessage>>(
              "SendAsync",
              ItExpr.IsAny<HttpRequestMessage>(),
              ItExpr.IsAny<CancellationToken>()
           )
           .ReturnsAsync(new HttpResponseMessage
           {
               StatusCode = HttpStatusCode.OK,
               Content = new StringContent("<html>...登入页面...</html>")
           });

        var client = new HttpClient(handlerMock.Object);
        _mockHttpClientFactory.Setup(_ => _.CreateClient(It.IsAny<string>())).Returns(client);

        // Act & Assert
        await Assert.ThrowsAsync<XAUAT.EduApi.Exceptions.UnAuthenticationError>(() => _service.GetAllTrainProgram(cookie, id));
    }

    [Fact]
    public async Task GetAllTrainProgram_ShouldReturnTestFixtureData_WhenTestAccountMatched()
    {
        var resolver = new Mock<ITestAccountResolver>();
        resolver.Setup(x => x.IsTestAccount("cookie", "20239999")).Returns(true);

        var provider = new Mock<ITestDataProvider>();
        provider.Setup(x => x.GetProgramAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new PlanCourse
                {
                    Name = "测试软件工程",
                    TermStr = "第四学期"
                }
            ]);

        var service = new ProgramService(
            _mockHttpClientFactory.Object,
            _mockCacheService.Object,
            null,
            resolver.Object,
            provider.Object);

        var result = await service.GetAllTrainProgram("cookie", "20239999");

        Assert.Single(result);
        Assert.Equal("测试软件工程", result[0].Name);
        _mockCacheService.Verify(x => x.GetOrCreateAsync(
            It.IsAny<string>(),
            It.IsAny<Func<Task<List<PlanCourse>>>>(),
            It.IsAny<TimeSpan?>(),
            It.IsAny<CacheLevel>(),
            It.IsAny<int>(),
            It.IsAny<CancellationToken>()), Times.Never);
        _mockHttpClientFactory.Verify(x => x.CreateClient(It.IsAny<string>()), Times.Never);
    }
}
