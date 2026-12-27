using EduApi.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Moq;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Services;
namespace XAUAT.EduApi.Tests.Services;
public class UserAccessServiceTests
{
    private static (UserAccessService Service, IDbContextFactory<EduContext> Factory) Create()
    {
        var options = new DbContextOptionsBuilder<EduContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var factory = new Mock<IDbContextFactory<EduContext>>();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new EduContext(options));
        return (new UserAccessService(factory.Object, new ServiceConfiguration()), factory.Object);
    }
    [Fact]
    public async Task Should_preserve_key_across_management_sessions_and_reject_wrong_purpose()
    {
        var (service, _) = Create();
        var issued = await service.Issue("a", "key", "desktop", "exams:read", TimeSpan.FromDays(1));
        await service.Issue("a", "session", "", "", TimeSpan.FromMinutes(10));
        await service.Issue("a", "session", "", "", TimeSpan.FromMinutes(10));
        Assert.Equal(issued.Record.Id, (await service.Validate(issued.Token, "key"))!.Id);
        Assert.Null(await service.Validate(issued.Token, "session"));
        Assert.Null(await service.Validate(issued.Token + "x", "key"));
        Assert.NotEqual(issued.Token, issued.Record.Digest);
    }
    [Fact]
    public async Task Should_name_school_in_keys_and_reject_keys_of_other_schools()
    {
        var (xauat, factory) = Create();
        var nwpu = new UserAccessService(factory, new ServiceConfiguration { SchoolCode = "NW-PU_1" });
        var protector = new EphemeralDataProtectionProvider().CreateProtector("test");
        var issued = await xauat.Issue("a", "key", "pc", "exams:read", TimeSpan.FromDays(1));
        var created = await nwpu.CreateOnce("a", Guid.NewGuid().ToString("N"), "pc", "", "calendar:read", 90, protector);
        var session = await nwpu.Issue("a", "session", "", "", TimeSpan.FromDays(1));

        Assert.StartsWith($"lum_key_XAUAT.{issued.Record.Id}.", issued.Token);
        Assert.StartsWith($"lum_key_NW-PU_1.{created.Record.Id}.", created.Token);
        Assert.StartsWith($"lum_session_{session.Record.Id}.", session.Token);
        Assert.NotNull(await xauat.Validate(issued.Token, "key"));
        Assert.NotNull(await nwpu.Validate(created.Token!, "key"));
        Assert.Null(await nwpu.Validate(issued.Token, "key"));
        Assert.Null(await xauat.Validate(created.Token!, "key"));
        Assert.Null(await xauat.Validate(issued.Token.Replace("XAUAT.", ""), "key"));
        Assert.Null(await xauat.Validate(issued.Token.Replace("lum_key_", "lum_mcp_"), "key"));
    }
    [Fact]
    public async Task Should_reject_existing_grant_when_parent_revoked()
    {
        var (service, factory) = Create();
        var key = await service.Issue("a", "key", "desktop", "exams:read", TimeSpan.FromDays(1));
        var grant = await service.Issue("a", "grant", "", "exams:read", TimeSpan.FromSeconds(30), key.Record.Id);
        Assert.NotNull(await service.Validate(grant.Token, "grant"));
        await using var db = await factory.CreateDbContextAsync();
        (await db.UserAccessRecords.FindAsync(key.Record.Id))!.RevokedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        Assert.Null(await service.Validate(key.Token, "key"));
        Assert.Null(await service.Validate(grant.Token, "grant"));
    }
    [Fact]
    public async Task Should_reject_expired_key_and_cross_account_grant()
    {
        var (service, _) = Create();
        var expired = await service.Issue("a", "key", "phone", "calendar:read", TimeSpan.FromSeconds(-1));
        Assert.Null(await service.Validate(expired.Token, "key"));
        var parent = await service.Issue("a", "key", "desktop", "exams:read", TimeSpan.FromDays(1));
        var grant = await service.Issue("b", "grant", "", "exams:read", TimeSpan.FromSeconds(30), parent.Record.Id);
        Assert.Null(await service.Validate(grant.Token, "grant"));
    }

    [Fact]
    public async Task Should_replay_same_secret_without_creating_duplicate_when_response_lost()
    {
        var (service, factory) = Create();
        var protector = new EphemeralDataProtectionProvider().CreateProtector("test");
        var operation = Guid.NewGuid().ToString("N");
        var first = await service.CreateOnce("a", operation, "laptop", "", "exams:read", 90, protector);
        var retry = await service.CreateOnce("a", operation.ToUpperInvariant(), "laptop", "", "exams:read", 90, protector);
        Assert.False(first.Replayed);
        Assert.True(retry.Replayed);
        Assert.Equal(first.Token, retry.Token);
        Assert.Equal(first.Record.Id, retry.Record.Id);
        await using var db = await factory.CreateDbContextAsync();
        Assert.Single(await db.UserAccessRecords.ToListAsync());
        Assert.DoesNotContain(first.Token!, (await db.UserAccessRecords.SingleAsync()).Payload);
        Assert.DoesNotContain(first.Token!, (await db.UserAccessRecords.SingleAsync()).ProtectedSecret);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateOnce("a", operation, "changed", "", "exams:read", 90, protector));
        var other = await service.CreateOnce("b", operation, "laptop", "", "exams:read", 90, protector);
        Assert.NotEqual(first.Record.Id, other.Record.Id);
    }
    [Fact]
    public async Task Should_replay_same_secret_after_time_passes_without_reactivating_revoked_key()
    {
        var (service, factory) = Create();
        var protector = new EphemeralDataProtectionProvider().CreateProtector("test");
        var operation = Guid.NewGuid().ToString("N");
        var first = await service.CreateOnce("a", operation, "calendar", "", "calendar:read", 365, protector);
        await using var db = await factory.CreateDbContextAsync();
        var key = (await db.UserAccessRecords.FindAsync(first.Record.Id))!;
        key.CreatedAt = DateTime.UtcNow.AddMinutes(-11);
        await db.SaveChangesAsync();
        var expired = await service.CreateOnce("a", operation, "calendar", "", "calendar:read", 365, protector);
        Assert.Equal(first.Record.Id, expired.Record.Id);
        Assert.Equal(first.Token, expired.Token);
        key.CreatedAt = DateTime.UtcNow;
        key.RevokedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        var revoked = await service.CreateOnce("a", operation, "calendar", "", "calendar:read", 365, protector);
        Assert.Null(revoked.Token);
        Assert.Single(await db.UserAccessRecords.ToListAsync());
    }

    [Fact]
    public async Task Should_replay_existing_creation_without_current_snapshot_but_require_snapshot_for_new_operation()
    {
        var (service, _) = Create();
        var protector = new EphemeralDataProtectionProvider().CreateProtector("test");
        var operation = Guid.NewGuid().ToString("N");
        var first = await service.CreateOnce("a", operation, "pc", "", "courses:read", 90, protector);
        var replay = await service.CreateOnce("a", operation, "pc", "", "courses:read", 90, protector, requireSnapshot: true);
        Assert.Equal(first.Token, replay.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateOnce("a", Guid.NewGuid().ToString("N"), "pc", "", "courses:read", 90, protector, requireSnapshot: true));
    }

    [Fact]
    public async Task Should_reveal_own_key_after_new_login_without_device_copy()
    {
        var (service, factory) = Create();
        var protector = new EphemeralDataProtectionProvider().CreateProtector("test");
        var first = await service.CreateOnce("a", Guid.NewGuid().ToString("N"), "pc", "", "courses:read", 90, protector);
        await using var db = await factory.CreateDbContextAsync();
        (await db.UserAccessRecords.FindAsync(first.Record.Id))!.CreatedAt = DateTime.UtcNow.AddDays(-1);
        await db.SaveChangesAsync();
        var session = await service.Issue("a", "session", "", "", TimeSpan.FromMinutes(10));
        Assert.Equal(first.Token, await service.RevealForSession(session.Token, first.Record.Id, protector));
        var other = await service.Issue("b", "session", "", "", TimeSpan.FromMinutes(10));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.RevealForSession(other.Token, first.Record.Id, protector));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.RevealForSession(session.Token, "missing", protector));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.RevealForSession(session.Token, session.Record.Id, protector));
    }
    [Fact]
    public async Task Should_allow_viewing_revoked_key_without_restoring_access()
    {
        var (service, factory) = Create();
        var session = await service.Issue("a", "session", "", "", TimeSpan.FromMinutes(10));
        var protector = new EphemeralDataProtectionProvider().CreateProtector("test");
        var first = await service.CreateOnce("a", Guid.NewGuid().ToString("N"), "phone", "", "calendar:read", 365, protector);
        await using var db = await factory.CreateDbContextAsync();
        (await db.UserAccessRecords.FindAsync(first.Record.Id))!.RevokedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        Assert.Equal(first.Token, await service.RevealForSession(session.Token, first.Record.Id, protector));
        Assert.Null(await service.Validate(first.Token!, "key"));
    }
    [Fact]
    public async Task Should_report_unrecoverable_legacy_key_and_fail_closed_on_wrong_keyring_or_corruption()
    {
        var (service, factory) = Create();
        var session = await service.Issue("a", "session", "", "", TimeSpan.FromMinutes(10));
        var protector = new EphemeralDataProtectionProvider().CreateProtector("test");
        var legacy = await service.Issue("a", "key", "old", "courses:read", TimeSpan.FromDays(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RevealForSession(session.Token, legacy.Record.Id, protector));
        var first = await service.CreateOnce("a", Guid.NewGuid().ToString("N"), "pc", "", "courses:read", 90, protector);
        var wrongProtector = new EphemeralDataProtectionProvider().CreateProtector("test");
        await Assert.ThrowsAsync<System.Security.Cryptography.CryptographicException>(() => service.RevealForSession(session.Token, first.Record.Id, wrongProtector));
        await using var db = await factory.CreateDbContextAsync();
        (await db.UserAccessRecords.FindAsync(first.Record.Id))!.Digest = UserAccessService.Digest("wrong");
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<System.Security.Cryptography.CryptographicException>(() => service.RevealForSession(session.Token, first.Record.Id, protector));
    }

    [Fact]
    public async Task Should_restore_exact_legacy_device_copy_without_rotating_or_reactivating_key()
    {
        var (service, factory) = Create();
        var session = await service.Issue("a", "session", "", "", TimeSpan.FromMinutes(10));
        var protector = new EphemeralDataProtectionProvider().CreateProtector("test");
        var old = await service.Issue("a", "key", "old", "courses:read", TimeSpan.FromDays(1));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.RestoreLegacySecret("b", old.Record.Id, old.Token, protector));
        await Assert.ThrowsAsync<ArgumentException>(() => service.RestoreLegacySecret("a", old.Record.Id, "wrong", protector));
        await using var db = await factory.CreateDbContextAsync();
        (await db.UserAccessRecords.FindAsync(old.Record.Id))!.RevokedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        await service.RestoreLegacySecret("a", old.Record.Id, old.Token, protector);
        Assert.Equal(old.Token, await service.RevealForSession(session.Token, old.Record.Id, protector));
        Assert.Null(await service.Validate(old.Token, "key"));
        Assert.Single(await db.UserAccessRecords.Where(k => k.Kind == "key").ToListAsync());
    }

    [Fact]
    public async Task Should_read_preserved_legacy_ciphertext_and_keep_expired_key_invalid()
    {
        var (service, factory) = Create();
        var session = await service.Issue("a", "session", "", "", TimeSpan.FromMinutes(10));
        var protector = new EphemeralDataProtectionProvider().CreateProtector("test");
        var old = await service.Issue("a", "key", "old", "calendar:read", TimeSpan.FromDays(-1));
        await using var db = await factory.CreateDbContextAsync();
        var record = (await db.UserAccessRecords.FindAsync(old.Record.Id))!;
        record.Payload = System.Text.Json.JsonSerializer.Serialize(new UserAccessService.Replay("legacy", protector.Protect(old.Token)));
        await db.SaveChangesAsync();
        Assert.Equal(old.Token, await service.RevealForSession(session.Token, old.Record.Id, protector));
        Assert.Null(await service.Validate(old.Token, "key"));
        // The new column can retain the same ciphertext independently of replay cleanup.
        record.ProtectedSecret = protector.Protect(old.Token);
        record.Payload = System.Text.Json.JsonSerializer.Serialize(new UserAccessService.Replay("legacy", ""));
        await db.SaveChangesAsync();
        Assert.Equal(old.Token, await service.RevealForSession(session.Token, old.Record.Id, protector));
    }
}
