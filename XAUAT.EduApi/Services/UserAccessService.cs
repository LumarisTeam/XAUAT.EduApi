using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using EduApi.Data;
using EduApi.Data.Models;
using Microsoft.EntityFrameworkCore;
using XAUAT.EduApi.Extensions;
namespace XAUAT.EduApi.Services;

public class UserAccessService(IDbContextFactory<EduContext> factory, ServiceConfiguration configuration)
{
    /// MCP keys name the school because Luminous serves every school and has to find the issuer.
    /// Other credentials are only ever sent to this service.
    private string Prefix(string purpose) => purpose == "mcp" ? $"lum_mcp_{configuration.SchoolCode}." : $"lum_{purpose}_";
    private string NewToken(string purpose, string id) =>
        $"{Prefix(purpose)}{id}." + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    public static bool HasScope(UserAccessRecord record, string scope) => record.Scopes.Split(' ').Contains(scope);
    public async Task<(UserAccessRecord Record, string Token)> Issue(string subject, string purpose, string name, string scopes, TimeSpan ttl, string parent = "")
    {
        var id = Guid.NewGuid().ToString("N");
        var token = NewToken(purpose, id);
        var record = new UserAccessRecord { Id = id, Subject = subject, Purpose = purpose, Name = name, Scopes = scopes, Digest = Digest(token), ExpiresAt = DateTime.UtcNow.Add(ttl), ParentId = parent };
        await using var db = await factory.CreateDbContextAsync();
        db.UserAccessRecords.Add(record);
        await db.SaveChangesAsync();
        return (record, token);
    }
    public sealed record Replay(string Fingerprint, string Secret);
    public sealed record Creation(UserAccessRecord Record, string? Token, bool Replayed);

    // The database primary key arbitrates concurrent requests across instances.
    public async Task<Creation> CreateOnce(string subject, string operation, string purpose, string name, string scopes, int days, IDataProtector protector, bool requireSnapshot = false)
    {
        if (!Guid.TryParseExact(operation, "N", out var operationId)) throw new ArgumentException("invalid_operation_id");
        var id = Digest(subject + "|create|" + operationId.ToString("N")).ToLowerInvariant();
        var fingerprint = Digest(JsonSerializer.Serialize(new { purpose, name, scopes, days }));
        await using var db = await factory.CreateDbContextAsync();
        var existing = await db.UserAccessRecords.FindAsync(id);
        Creation Recover(UserAccessRecord record)
        {
            var replay = JsonSerializer.Deserialize<Replay>(record.Payload);
            if (replay == null || replay.Fingerprint != fingerprint) throw new InvalidOperationException("idempotency_conflict");
            var ciphertext = record.ProtectedSecret.Length > 0 ? record.ProtectedSecret : replay.Secret;
            var token = record.RevokedAt == null && record.ExpiresAt > DateTime.UtcNow && ciphertext.Length > 0
                ? protector.Unprotect(ciphertext) : null;
            return new Creation(record, token, true);
        }
        if (existing != null) return Recover(existing);
        if (requireSnapshot && !await db.UserAccessRecords.AnyAsync(k => k.Subject == subject && k.Purpose == "snapshot" && k.ExpiresAt > DateTime.UtcNow)) throw new InvalidOperationException("sync_required");
        var token = NewToken(purpose, id);
        var record = new UserAccessRecord { Id = id, Subject = subject, Purpose = purpose, Name = name, Scopes = scopes, Digest = Digest(token), ExpiresAt = DateTime.UtcNow.AddDays(days), ProtectedSecret = protector.Protect(token), Payload = JsonSerializer.Serialize(new Replay(fingerprint, "")) };
        db.UserAccessRecords.Add(record);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            var winner = await db.UserAccessRecords.FindAsync(id);
            if (winner == null) throw;
            return Recover(winner);
        }
        return new Creation(record, token, false);
    }

    /// Replaces the shared snapshot. A concurrent first sync or a concurrent delete
    /// makes the save fail, so the row is read again and written once more.
    public async Task SaveSnapshot(string subject, string payload, TimeSpan ttl)
    {
        var id = Digest(subject);
        for (var attempt = 0; ; attempt++)
        {
            await using var db = await factory.CreateDbContextAsync();
            var record = await db.UserAccessRecords.FindAsync(id);
            if (record == null) { record = new UserAccessRecord { Id = id, Subject = subject, Purpose = "snapshot" }; db.Add(record); }
            record.Payload = payload;
            // The cleanup grace period counts from the last sync, not from the first one.
            record.CreatedAt = DateTime.UtcNow;
            record.ExpiresAt = record.CreatedAt.Add(ttl);
            try { await db.SaveChangesAsync(); return; }
            catch (DbUpdateException) when (attempt < 2) { }
        }
    }

    public const string StudentSubjectPrefix = "xauat:undergraduate:";
    public static string StudentSubject(IEnumerable<string> studentIds) =>
        StudentSubjectPrefix + string.Join(',', studentIds.Distinct().Order(StringComparer.Ordinal));

    /// The school can add or remove a student record on an existing account. Keys issued under
    /// an overlapping ID set follow the newly verified subject so their owner can still manage
    /// them. The old snapshot is dropped: reads need a sync for the new set first.
    public async Task<int> AdoptOverlappingSubjects(string subject)
    {
        if (!subject.StartsWith(StudentSubjectPrefix, StringComparison.Ordinal)) return 0;
        var ids = subject[StudentSubjectPrefix.Length..].Split(',');
        await using var db = await factory.CreateDbContextAsync();
        var overlapping = new HashSet<string>();
        foreach (var id in ids)
        {
            // Contains only narrows the candidates. Ownership is decided on exact IDs.
            var candidates = await db.UserAccessRecords
                .Where(k => k.Subject != subject && k.Subject.Contains(id) && (k.Purpose == "mcp" || k.Purpose == "cal" || k.Purpose == "snapshot"))
                .Select(k => k.Subject).Distinct().ToListAsync();
            overlapping.UnionWith(candidates.Where(s => s.StartsWith(StudentSubjectPrefix, StringComparison.Ordinal) &&
                s[StudentSubjectPrefix.Length..].Split(',').Contains(id)));
        }
        if (overlapping.Count == 0) return 0;
        await using var transaction = await db.Database.BeginTransactionAsync();
        var moved = await db.UserAccessRecords.Where(k => overlapping.Contains(k.Subject) && (k.Purpose == "mcp" || k.Purpose == "cal"))
            .ExecuteUpdateAsync(update => update.SetProperty(k => k.Subject, subject));
        await db.UserAccessRecords.Where(k => overlapping.Contains(k.Subject) && k.Purpose != "mcp" && k.Purpose != "cal").ExecuteDeleteAsync();
        await transaction.CommitAsync();
        return moved;
    }

    /// Only management-session subjects may request their encrypted personal key.
    public async Task<string> Reveal(string subject, string id, IDataProtector protector)
    {
        await using var db = await factory.CreateDbContextAsync();
        var record = await db.UserAccessRecords.SingleOrDefaultAsync(k => k.Id == id && k.Subject == subject && (k.Purpose == "mcp" || k.Purpose == "cal"));
        if (record == null) throw new KeyNotFoundException();
        var ciphertext = record.ProtectedSecret;
        if (string.IsNullOrEmpty(ciphertext) && !string.IsNullOrEmpty(record.Payload))
            ciphertext = JsonSerializer.Deserialize<Replay>(record.Payload)?.Secret ?? "";
        if (string.IsNullOrEmpty(ciphertext)) throw new InvalidOperationException("secret_not_retained");
        var token = protector.Unprotect(ciphertext);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(record.Digest), Encoding.ASCII.GetBytes(Digest(token))))
            throw new CryptographicException("Stored key material does not match its digest.");
        return token;
    }

    public async Task RestoreLegacySecret(string subject, string id, string token, IDataProtector protector)
    {
        await using var db = await factory.CreateDbContextAsync();
        var record = await db.UserAccessRecords.SingleOrDefaultAsync(k => k.Id == id && k.Subject == subject && (k.Purpose == "mcp" || k.Purpose == "cal"));
        if (record == null) throw new KeyNotFoundException();
        if (token.Length > 256 || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(record.Digest), Encoding.ASCII.GetBytes(Digest(token))))
            throw new ArgumentException("key_mismatch");
        record.ProtectedSecret = protector.Protect(token);
        await db.SaveChangesAsync();
    }

    public async Task<UserAccessRecord?> Validate(string token, string purpose)
    {
        var prefix = Prefix(purpose);
        if (token.Length > 256 || !token.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var pieces = token[prefix.Length..].Split('.');
        if (pieces.Length != 2) return null;
        var id = pieces[0];
        await using var db = await factory.CreateDbContextAsync();
        var key = await db.UserAccessRecords.FindAsync(id);
        if (key == null || key.Purpose != purpose || key.RevokedAt != null || key.ExpiresAt <= DateTime.UtcNow ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(key.Digest), Encoding.ASCII.GetBytes(Digest(token)))) return null;
        if (key.ParentId.Length > 0)
        {
            var parent = await db.UserAccessRecords.FindAsync(key.ParentId);
            if (parent == null || parent.Subject != key.Subject || parent.Purpose != "mcp" || parent.RevokedAt != null || parent.ExpiresAt <= DateTime.UtcNow || parent.Scopes != key.Scopes) return null;
        }
        key.LastUsedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return key;
    }
}
