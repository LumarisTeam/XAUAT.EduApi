using EduApi.Data;
using Microsoft.EntityFrameworkCore;
namespace XAUAT.EduApi.Services;

/// Removes expired capabilities and snapshots without touching school login caches.
public class UserAccessCleanupService(IDbContextFactory<EduContext> factory, ILogger<UserAccessCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        do
        {
            try
            {
                await CleanAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception) { logger.LogWarning("用户授权数据清理暂时失败，将在下一轮重试"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task CleanAsync(CancellationToken stoppingToken)
    {
        await using var db = await factory.CreateDbContextAsync(stoppingToken);
        var now = DateTime.UtcNow;
        var grace = now.AddMinutes(-15);
        // Personal key ciphertext is retained for owner access. Only transient
        // sessions, internal grants and data snapshots are expired here.
        await db.UserAccessRecords.Where(k => k.ExpiresAt <= now && (k.Purpose == "session" || k.Purpose == "grant" || k.Purpose == "snapshot")).ExecuteDeleteAsync(stoppingToken);
        // CreatedAt is reset by every sync, so a snapshot refreshed for a pending key creation is kept.
        await db.UserAccessRecords.Where(k => k.Purpose == "snapshot" && !db.UserAccessRecords.Any(a => a.Subject == k.Subject && (a.Purpose == "mcp" || a.Purpose == "cal") && a.ExpiresAt > now && a.RevokedAt == null) && k.CreatedAt < grace).ExecuteDeleteAsync(stoppingToken);
    }
}
