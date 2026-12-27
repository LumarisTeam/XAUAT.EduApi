using EduApi.Data;
using EduApi.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using XAUAT.EduApi.Tests.TestSupport;

namespace XAUAT.EduApi.Tests.Services;

public class UserAccessMigrationTests
{
    [Fact]
    public async Task Should_apply_all_migrations_when_sqlite_database_is_new()
    {
        using var factory = await SqliteContextFactory.CreateAsync();
        await using var db = factory.CreateDbContext();

        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        db.UserAccessRecords.Add(new UserAccessRecord { Id = "a", ExpiresAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        Assert.Equal("", (await db.UserAccessRecords.AsNoTracking().SingleAsync()).ProtectedSecret);
    }

    [Fact]
    public async Task Should_keep_replay_ciphertext_when_sqlite_database_is_upgraded()
    {
        using var factory = new SqliteContextFactory();
        await using var db = factory.CreateDbContext();
        await db.GetService<IMigrator>().MigrateAsync("20261226000100_AddUserAccessRecords");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "UserAccessRecords" ("Id", "Subject", "Purpose", "Name", "Scopes", "Digest", "ParentId", "Payload", "CreatedAt", "ExpiresAt") VALUES
              ('key', 's', 'mcp', '', '', '', '', '{{"Fingerprint":"f","Secret":"cipher"}}', '2026-12-26 00:00:00', '2027-12-26 00:00:00'),
              ('plain', 's', 'cal', '', '', '', '', '', '2026-12-26 00:00:00', '2027-12-26 00:00:00'),
              ('snap', 's', 'snapshot', '', '', '', '', '{{"Secret":"not a key"}}', '2026-12-26 00:00:00', '2027-12-26 00:00:00');
            """);

        await db.Database.MigrateAsync();

        var secrets = await db.UserAccessRecords.ToDictionaryAsync(k => k.Id, k => k.ProtectedSecret);
        Assert.Equal("cipher", secrets["key"]);
        Assert.Equal("", secrets["plain"]);
        Assert.False(secrets.ContainsKey("snap"));
        // 旧格式的密钥保留在列表中，但已经失效。
        Assert.All(await db.UserAccessRecords.AsNoTracking().ToListAsync(), k =>
        {
            Assert.Equal("key", k.Kind);
            Assert.Equal("", k.Purpose);
            Assert.InRange(k.RevokedAt!.Value, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5));
        });
    }

    [Fact]
    public void Should_generate_jsonb_expression_when_provider_is_postgres()
    {
        using var db = new EduContext(new DbContextOptionsBuilder<EduContext>()
            .UseNpgsql("Host=localhost;Database=unused;Username=unused").Options);

        // 只离线生成脚本，不建立连接。
        var script = db.GetService<IMigrator>().GenerateScript("20260602012659_AddExamRecords");
        if (Environment.GetEnvironmentVariable("EDUAPI_TEST_SCRIPT_PATH") is { Length: > 0 } path) File.WriteAllText(path, script);

        Assert.Contains("""COALESCE("Payload"::jsonb ->> 'Secret', '')""", script);
        Assert.DoesNotContain("json_extract", script);
    }
}
