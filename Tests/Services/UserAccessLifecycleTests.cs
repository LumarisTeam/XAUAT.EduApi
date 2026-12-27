using EduApi.Data.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Services;
using XAUAT.EduApi.Tests.TestSupport;

namespace XAUAT.EduApi.Tests.Services;

/// <summary>快照写入、清理宽限与学籍集合变化。全部跑在真实 SQLite 上。</summary>
public class UserAccessLifecycleTests
{
    private static readonly TimeSpan Month = TimeSpan.FromDays(30);
    private static string Subject(params string[] ids) => UserAccessService.StudentSubject(ids);

    private static async Task<List<UserAccessRecord>> Records(SqliteContextFactory factory)
    {
        await using var db = factory.CreateDbContext();
        return await db.UserAccessRecords.AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task Should_keep_one_snapshot_when_first_syncs_race()
    {
        using var factory = await SqliteContextFactory.CreateAsync();
        var service = new UserAccessService(factory, new ServiceConfiguration());
        factory.BeforeNextSave = () => service.SaveSnapshot("a", "courses:read", "first", Month);

        await service.SaveSnapshot("a", "courses:read", "second", Month);

        Assert.Equal("second", Assert.Single(await Records(factory)).Payload);
    }

    [Fact]
    public async Task Should_write_snapshot_again_when_row_is_deleted_during_sync()
    {
        using var factory = await SqliteContextFactory.CreateAsync();
        var service = new UserAccessService(factory, new ServiceConfiguration());
        await service.SaveSnapshot("a", "courses:read", "old", Month);
        factory.BeforeNextSave = async () =>
        {
            await using var db = factory.CreateDbContext();
            await db.UserAccessRecords.ExecuteDeleteAsync();
        };

        await service.SaveSnapshot("a", "courses:read", "new", Month);

        Assert.Equal("new", Assert.Single(await Records(factory)).Payload);
    }

    [Fact]
    public async Task Should_keep_refreshed_snapshot_without_key_until_grace_period_ends()
    {
        using var factory = await SqliteContextFactory.CreateAsync();
        var service = new UserAccessService(factory, new ServiceConfiguration());
        var cleanup = new UserAccessCleanupService(factory, NullLogger<UserAccessCleanupService>.Instance);
        async Task Age()
        {
            await using var db = factory.CreateDbContext();
            await db.UserAccessRecords.ExecuteUpdateAsync(u => u.SetProperty(k => k.CreatedAt, DateTime.UtcNow.AddMinutes(-16)));
        }
        await service.SaveSnapshot("a", "courses:read", "old", Month);
        await Age();

        await service.SaveSnapshot("a", "courses:read", "new", Month);
        await cleanup.CleanAsync(CancellationToken.None);
        Assert.Single(await Records(factory));

        await Age();
        await cleanup.CleanAsync(CancellationToken.None);
        Assert.Empty(await Records(factory));
    }

    [Fact]
    public async Task Should_move_keys_and_drop_old_snapshot_when_student_id_set_changes()
    {
        using var factory = await SqliteContextFactory.CreateAsync();
        var service = new UserAccessService(factory, new ServiceConfiguration());
        var protector = new EphemeralDataProtectionProvider().CreateProtector("test");
        var old = Subject("111");
        var current = Subject("222", "111");
        await service.SaveSnapshot(old, "courses:read", "old", Month);
        var mcp = await service.CreateOnce(old, Guid.NewGuid().ToString("N"), "pc", "", "courses:read", 90, protector);
        var cal = await service.CreateOnce(old, Guid.NewGuid().ToString("N"), "phone", "", "calendar:read", 90, protector);
        var session = await service.Issue(old, "session", "", "", TimeSpan.FromMinutes(10));

        Assert.Equal(2, await service.AdoptOverlappingSubjects(current));

        Assert.Equal(current, (await service.Validate(mcp.Token!, "key"))!.Subject);
        Assert.Equal(cal.Token, await service.Reveal(current, cal.Record.Id, protector));
        Assert.Null(await service.Validate(session.Token, "session"));
        Assert.DoesNotContain(await Records(factory), k => k.Kind == "snapshot");
        Assert.Equal(0, await service.AdoptOverlappingSubjects(current));
    }

    [Theory]
    [InlineData("xauat:undergraduate:1112")]
    [InlineData("xauat:undergraduate:0111,222")]
    [InlineData("xauat:test:111")]
    public async Task Should_not_move_keys_when_ids_only_share_a_substring_or_namespace(string other)
    {
        using var factory = await SqliteContextFactory.CreateAsync();
        var service = new UserAccessService(factory, new ServiceConfiguration());
        var key = await service.Issue(other, "key", "pc", "courses:read", TimeSpan.FromDays(1));

        Assert.Equal(0, await service.AdoptOverlappingSubjects(Subject("111")));

        Assert.Equal(other, (await service.Validate(key.Token, "key"))!.Subject);
    }

    [Fact]
    public async Task Should_keep_only_snapshots_that_an_active_key_may_read()
    {
        using var factory = await SqliteContextFactory.CreateAsync();
        var service = new UserAccessService(factory, new ServiceConfiguration());
        foreach (var scope in new[] { "courses:read", "exams:read", "scores:read" }) await service.SaveSnapshot("a", scope, scope, Month);
        await service.SaveSnapshot("b", "scores:read", "other", Month);
        await service.Issue("a", "key", "pc", "courses:read scores:read", TimeSpan.FromDays(1));
        await service.Issue("a", "key", "expired", "exams.seat:read exams:read", TimeSpan.FromDays(-1));

        await service.DropUnusedSnapshots("a");

        Assert.Equal("courses:read", await service.ReadSnapshot("a", "courses:read"));
        Assert.Null(await service.ReadSnapshot("a", "exams:read"));
        Assert.Equal("scores:read", await service.ReadSnapshot("a", "scores:read"));
        Assert.Equal("other", await service.ReadSnapshot("b", "scores:read"));

        await using (var db = factory.CreateDbContext())
            await db.UserAccessRecords.ExecuteUpdateAsync(u => u.SetProperty(k => k.CreatedAt, DateTime.UtcNow.AddMinutes(-16)));
        await new UserAccessCleanupService(factory, NullLogger<UserAccessCleanupService>.Instance).CleanAsync(CancellationToken.None);
        Assert.NotNull(await service.ReadSnapshot("a", "scores:read"));
        Assert.Null(await service.ReadSnapshot("b", "scores:read"));
    }
}
