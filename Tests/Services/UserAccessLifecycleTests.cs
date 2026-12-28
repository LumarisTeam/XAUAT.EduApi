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
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Write(string payload)
        {
            await start.Task;
            await service.SaveSnapshot("a", "courses:read", payload, Month);
        }
        var writes = Task.WhenAll(Write("first"), Write("second"));
        start.SetResult();
        await writes;
        Assert.Contains(Assert.Single(await Records(factory)).Payload, new[] { "first", "second" });
    }

    [Fact]
    public async Task Should_store_school_cookie_encrypted_and_drop_it_without_active_keys()
    {
        using var factory = await SqliteContextFactory.CreateAsync();
        var service = new UserAccessService(factory, new ServiceConfiguration());
        var protector = new EphemeralDataProtectionProvider().CreateProtector("school-cookie");
        await service.SaveSchoolCookie("a", "SESSION=secret", protector, Month);

        var record = Assert.Single(await Records(factory));
        Assert.Equal(UserAccessService.SchoolCookieKind, record.Kind);
        Assert.DoesNotContain("secret", record.ProtectedSecret);
        Assert.Equal("SESSION=secret", await service.ReadSchoolCookie("a", protector));
        Assert.Null(await service.ReadSchoolCookie("b", protector));
        Assert.Null(await service.ReadSchoolCookie("a", new EphemeralDataProtectionProvider().CreateProtector("other")));

        await new UserAccessCleanupService(factory, NullLogger<UserAccessCleanupService>.Instance).CleanAsync(CancellationToken.None);
        Assert.Empty(await Records(factory));

        await service.SaveSchoolCookie("a", "SESSION=secret", protector, Month);
        await service.Issue("a", "key", "pc", "courses:read", TimeSpan.FromDays(1));
        await new UserAccessCleanupService(factory, NullLogger<UserAccessCleanupService>.Instance).CleanAsync(CancellationToken.None);
        Assert.Equal("SESSION=secret", await service.ReadSchoolCookie("a", protector));
    }

    [Fact]
    public async Task Should_replace_snapshot_in_place_and_write_it_again_after_deletion()
    {
        using var factory = await SqliteContextFactory.CreateAsync();
        var service = new UserAccessService(factory, new ServiceConfiguration());
        await service.SaveSnapshot("a", "courses:read", "old", Month);
        factory.Commands.Clear();

        await service.SaveSnapshot("a", "courses:read", "new", Month);

        Assert.Contains("ON CONFLICT", Assert.Single(factory.Commands));
        Assert.Equal("new", Assert.Single(await Records(factory)).Payload);

        await using (var db = factory.CreateDbContext()) await db.UserAccessRecords.ExecuteDeleteAsync();
        await service.SaveSnapshot("a", "courses:read", "again", Month);
        Assert.Equal("again", Assert.Single(await Records(factory)).Payload);
    }

    [Fact]
    public async Task Should_recover_the_same_key_when_two_creations_pass_the_snapshot_check()
    {
        using var factory = await SqliteContextFactory.CreateAsync();
        var service = new UserAccessService(factory, new ServiceConfiguration());
        var protector = new EphemeralDataProtectionProvider().CreateProtector("test");
        var operation = Guid.NewGuid().ToString("N");
        await service.SaveSnapshot("a", "courses:read", "data", Month);
        Task<UserAccessService.Creation> Create() =>
            service.CreateOnce("a", operation, "pc", "", "courses:read", 90, protector, requireSnapshot: true);
        UserAccessService.Creation? winner = null;
        factory.BeforeNextSave = async () => winner = await Create();
        var replay = await Create();
        Assert.NotNull(winner);
        Assert.False(winner.Replayed);
        Assert.True(replay.Replayed);
        Assert.Equal(winner.Token, replay.Token);
        Assert.Single(await Records(factory), k => k.Kind == "key");
    }

    [Fact]
    public async Task Should_record_last_use_of_keys_at_most_once_a_minute_and_never_for_sessions()
    {
        using var factory = await SqliteContextFactory.CreateAsync();
        var service = new UserAccessService(factory, new ServiceConfiguration());
        var key = await service.Issue("a", "key", "pc", "courses:read", TimeSpan.FromDays(1));
        var session = await service.Issue("a", "session", "", "", TimeSpan.FromMinutes(10));
        async Task<DateTime?> LastUse(string id) => (await Records(factory)).Single(k => k.Id == id).LastUsedAt;

        Assert.NotNull(await service.Validate(session.Token, "session"));
        Assert.Null(await LastUse(session.Record.Id));

        await service.Validate(key.Token, "key");
        var first = await LastUse(key.Record.Id);
        Assert.NotNull(first);
        await service.Validate(key.Token, "key");
        Assert.Equal(first, await LastUse(key.Record.Id));

        await using (var db = factory.CreateDbContext())
            await db.UserAccessRecords.ExecuteUpdateAsync(u => u.SetProperty(k => k.LastUsedAt, DateTime.UtcNow.AddMinutes(-2)));
        await service.Validate(key.Token, "key");
        Assert.InRange((await LastUse(key.Record.Id))!.Value, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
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

        var (moved, records) = await service.OpenAccount(current);
        Assert.Equal(2, moved);
        Assert.Equal([cal.Record.Id, mcp.Record.Id], records.Select(k => k.Id));
        Assert.All(records, k => Assert.Equal(current, k.Subject));

        Assert.Equal(current, (await service.Validate(mcp.Token!, "key"))!.Subject);
        var renewed = await service.Issue(current, "session", "", "", TimeSpan.FromMinutes(10));
        Assert.Equal(cal.Token, await service.RevealForSession(renewed.Token, cal.Record.Id, protector));
        Assert.Null(await service.Validate(session.Token, "session"));
        Assert.DoesNotContain(await Records(factory), k => k.Kind == "snapshot");
        Assert.Equal(0, (await service.OpenAccount(current)).Moved);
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

        var (moved, records) = await service.OpenAccount(Subject("111"));
        Assert.Equal(0, moved);
        Assert.Empty(records);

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
