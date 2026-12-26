using System.Text.Json;
using EduApi.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using XAUAT.EduApi.Controllers.V1;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Services;

namespace XAUAT.EduApi.Tests.Controllers;

public class UserKeyRevealTests
{
    [Fact]
    public async Task Should_reveal_only_to_owner_management_session_and_disable_response_caching()
    {
        var options = new DbContextOptionsBuilder<EduContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var factory = new Mock<IDbContextFactory<EduContext>>();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new EduContext(options));
        var keys = new UserAccessService(factory.Object, new ServiceConfiguration());
        var protection = new EphemeralDataProtectionProvider();
        var issued = await keys.CreateOnce("owner", Guid.NewGuid().ToString("N"), "mcp", "pc", "courses:read", 90, protection.CreateProtector("user-key-creation-replay-v1"));
        var ownerSession = await keys.Issue("owner", "session", "", "", TimeSpan.FromMinutes(10));
        var otherSession = await keys.Issue("other", "session", "", "", TimeSpan.FromMinutes(10));
        UserKeysController Controller(string token)
        {
            var context = new DefaultHttpContext();
            context.Request.Headers.Authorization = "Bearer " + token;
            return new UserKeysController(keys, factory.Object, protection, Mock.Of<ICookieCodeService>(), Mock.Of<ITestAccountResolver>(), Mock.Of<ICourseService>(), Mock.Of<IExamService>(), null!, NullLogger<UserKeysController>.Instance)
            { ControllerContext = new ControllerContext { HttpContext = context } };
        }
        var controller = Controller(ownerSession.Token);
        var metadata = Assert.IsType<OkObjectResult>(await controller.List());
        var metadataJson = JsonSerializer.Serialize(metadata.Value);
        Assert.DoesNotContain(issued.Token!, metadataJson);
        Assert.DoesNotContain("ProtectedSecret", metadataJson);
        Assert.DoesNotContain("Digest", metadataJson);
        var result = Assert.IsType<OkObjectResult>(await controller.Reveal(issued.Record.Id));
        Assert.Equal(issued.Token, JsonSerializer.SerializeToElement(result.Value).GetProperty("token").GetString());
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
        Assert.Equal("no-cache", controller.Response.Headers.Pragma.ToString());
        Assert.IsType<NotFoundResult>(await Controller(otherSession.Token).Reveal(issued.Record.Id));
        Assert.IsType<NotFoundResult>(await Controller(ownerSession.Token).Reveal("unknown"));
        Assert.IsType<UnauthorizedObjectResult>(await Controller(issued.Token!).Reveal(issued.Record.Id));
        Assert.IsType<UnauthorizedObjectResult>(await Controller("").Reveal(issued.Record.Id));
        var legacy = await keys.Issue("owner", "cal", "old", "calendar:read", TimeSpan.FromDays(1));
        Assert.Equal(410, Assert.IsType<ObjectResult>(await Controller(ownerSession.Token).Reveal(legacy.Record.Id)).StatusCode);
        Assert.IsType<NotFoundResult>(await Controller(otherSession.Token).Restore(legacy.Record.Id, new UserKeysController.TokenRequest(legacy.Token)));
        Assert.IsType<BadRequestObjectResult>(await Controller(ownerSession.Token).Restore(legacy.Record.Id, new UserKeysController.TokenRequest("wrong")));
        Assert.IsType<NoContentResult>(await Controller(ownerSession.Token).Restore(legacy.Record.Id, new UserKeysController.TokenRequest(legacy.Token)));
        Assert.IsType<OkObjectResult>(await Controller(ownerSession.Token).Reveal(legacy.Record.Id));
        await using var db = await factory.Object.CreateDbContextAsync();
        (await db.UserAccessRecords.FindAsync(ownerSession.Record.Id))!.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        Assert.IsType<UnauthorizedObjectResult>(await Controller(ownerSession.Token).Reveal(issued.Record.Id));
    }
}
