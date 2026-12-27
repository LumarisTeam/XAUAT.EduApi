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
    /// Keys name the school because Luminous serves every school and has to find the issuer.
    /// Other credentials are only ever sent to this service.
    private string Prefix(string kind) => kind == "key" ? $"lum_key_{configuration.SchoolCode}." : $"lum_{kind}_";
    private string NewToken(string kind, string id) =>
        $"{Prefix(kind)}{id}." + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    public static bool HasScope(UserAccessRecord record, string scope) => record.Scopes.Split(' ').Contains(scope);
    public async Task<(UserAccessRecord Record, string Token)> Issue(string subject, string kind, string name, string scopes, TimeSpan ttl, string parent = "")
    {
        var id = Guid.NewGuid().ToString("N");
        var token = NewToken(kind, id);
        var record = new UserAccessRecord { Id = id, Subject = subject, Kind = kind, Name = name, Scopes = scopes, Digest = Digest(token), ExpiresAt = DateTime.UtcNow.Add(ttl), ParentId = parent };
        await using var db = await factory.CreateDbContextAsync();
        db.UserAccessRecords.Add(record);
        await db.SaveChangesAsync();
        return (record, token);
    }
    public sealed record Replay(string Fingerprint, string Secret);
    public sealed record Creation(UserAccessRecord Record, string? Token, bool Replayed);

    // The database primary key arbitrates concurrent requests across instances.
    public async Task<Creation> CreateOnce(string subject, string operation, string name, string purpose, string scopes, int days, IDataProtector protector, bool requireSnapshot = false)
    {
        if (!Guid.TryParseExact(operation, "N", out var operationId)) throw new ArgumentException("invalid_operation_id");
        var id = Digest(subject + "|create|" + operationId.ToString("N")).ToLowerInvariant();
        var fingerprint = Digest(JsonSerializer.Serialize(new { name, purpose, scopes, days }));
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
        // One usable snapshot is enough: a resource the school cannot deliver must not block the others.
        var needed = UserDataScopes.Snapshots(scopes.Split(' '));
        if (requireSnapshot && !await db.UserAccessRecords.AnyAsync(k => k.Subject == subject && k.Kind == "snapshot" && needed.Contains(k.Scopes) && k.ExpiresAt > DateTime.UtcNow)) throw new InvalidOperationException("sync_required");
        var token = NewToken("key", id);
        var record = new UserAccessRecord { Id = id, Subject = subject, Kind = "key", Name = name, Purpose = purpose, Scopes = scopes, Digest = Digest(token), ExpiresAt = DateTime.UtcNow.AddDays(days), ProtectedSecret = protector.Protect(token), Payload = JsonSerializer.Serialize(new Replay(fingerprint, "")) };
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

    /// Changes the note fields or the scopes of an own key. The key itself stays the same.
    /// Null leaves a field unchanged. Grants issued under the old scopes stop working at once.
    public async Task<UserAccessRecord> Update(string subject, string id, string? name, string? purpose, string? scopes)
    {
        await using var db = await factory.CreateDbContextAsync();
        var record = await db.UserAccessRecords.SingleOrDefaultAsync(k => k.Id == id && k.Subject == subject && k.Kind == "key");
        if (record == null) throw new KeyNotFoundException();
        if (scopes != null && scopes != record.Scopes)
        {
            if (record.RevokedAt != null || record.ExpiresAt <= DateTime.UtcNow) throw new InvalidOperationException("key_inactive");
            // A calendar key already sits in subscription URLs, so it must never gain other data.
            if (UserDataScopes.IsExclusive(record.Scopes) || UserDataScopes.IsExclusive(scopes)) throw new InvalidOperationException("scope_exclusive");
            record.Scopes = scopes;
        }
        if (name != null) record.Name = name;
        if (purpose != null) record.Purpose = purpose;
        await db.SaveChangesAsync();
        await DropUnusedSnapshots(subject);
        return record;
    }

    /// Scopes of all keys of the subject that can still read data.
    public async Task<HashSet<string>> ActiveScopes(string subject)
    {
        await using var db = await factory.CreateDbContextAsync();
        var now = DateTime.UtcNow;
        var scopes = await db.UserAccessRecords
            .Where(k => k.Subject == subject && k.Kind == "key" && k.RevokedAt == null && k.ExpiresAt > now)
            .Select(k => k.Scopes).ToListAsync();
        return scopes.SelectMany(s => s.Split(' ')).ToHashSet();
    }

    /// Deletes data that no active key may read any more.
    public async Task DropUnusedSnapshots(string subject)
    {
        await using var db = await factory.CreateDbContextAsync();
        var now = DateTime.UtcNow;
        await db.UserAccessRecords.Where(k => k.Subject == subject && k.Kind == "snapshot" && !db.UserAccessRecords.Any(a =>
                a.Subject == subject && a.Kind == "key" && a.RevokedAt == null && a.ExpiresAt > now && a.Scopes.Contains(k.Scopes)))
            .ExecuteDeleteAsync();
    }

    public async Task<string?> ReadSnapshot(string subject, string scope)
    {
        await using var db = await factory.CreateDbContextAsync();
        var record = await db.UserAccessRecords.FindAsync(SnapshotId(subject, scope));
        return record == null || record.ExpiresAt <= DateTime.UtcNow ? null : record.Payload;
    }

    private static string SnapshotId(string subject, string scope) => Digest($"{subject}|snapshot|{scope}");

    /// Replaces the shared snapshot of one scope. A concurrent first sync or a concurrent delete
    /// makes the save fail, so the row is read again and written once more.
    public async Task SaveSnapshot(string subject, string scope, string payload, TimeSpan ttl)
    {
        var id = SnapshotId(subject, scope);
        for (var attempt = 0; ; attempt++)
        {
            await using var db = await factory.CreateDbContextAsync();
            var record = await db.UserAccessRecords.FindAsync(id);
            if (record == null) { record = new UserAccessRecord { Id = id, Subject = subject, Kind = "snapshot", Scopes = scope }; db.Add(record); }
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
                .Where(k => k.Subject != subject && k.Subject.Contains(id) && (k.Kind == "key" || k.Kind == "snapshot"))
                .Select(k => k.Subject).Distinct().ToListAsync();
            overlapping.UnionWith(candidates.Where(s => s.StartsWith(StudentSubjectPrefix, StringComparison.Ordinal) &&
                s[StudentSubjectPrefix.Length..].Split(',').Contains(id)));
        }
        if (overlapping.Count == 0) return 0;
        await using var transaction = await db.Database.BeginTransactionAsync();
        var moved = await db.UserAccessRecords.Where(k => overlapping.Contains(k.Subject) && k.Kind == "key")
            .ExecuteUpdateAsync(update => update.SetProperty(k => k.Subject, subject));
        await db.UserAccessRecords.Where(k => overlapping.Contains(k.Subject) && k.Kind != "key").ExecuteDeleteAsync();
        await transaction.CommitAsync();
        return moved;
    }

    /// Only management-session subjects may request their encrypted personal key.
    public async Task<string> Reveal(string subject, string id, IDataProtector protector)
    {
        await using var db = await factory.CreateDbContextAsync();
        var record = await db.UserAccessRecords.SingleOrDefaultAsync(k => k.Id == id && k.Subject == subject && k.Kind == "key");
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
        var record = await db.UserAccessRecords.SingleOrDefaultAsync(k => k.Id == id && k.Subject == subject && k.Kind == "key");
        if (record == null) throw new KeyNotFoundException();
        if (token.Length > 256 || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(record.Digest), Encoding.ASCII.GetBytes(Digest(token))))
            throw new ArgumentException("key_mismatch");
        record.ProtectedSecret = protector.Protect(token);
        await db.SaveChangesAsync();
    }

    public async Task<UserAccessRecord?> Validate(string token, string kind)
    {
        var prefix = Prefix(kind);
        if (token.Length > 256 || !token.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var pieces = token[prefix.Length..].Split('.');
        if (pieces.Length != 2) return null;
        var id = pieces[0];
        await using var db = await factory.CreateDbContextAsync();
        var key = await db.UserAccessRecords.FindAsync(id);
        if (key == null || key.Kind != kind || key.RevokedAt != null || key.ExpiresAt <= DateTime.UtcNow ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(key.Digest), Encoding.ASCII.GetBytes(Digest(token)))) return null;
        if (key.ParentId.Length > 0)
        {
            var parent = await db.UserAccessRecords.FindAsync(key.ParentId);
            if (parent == null || parent.Subject != key.Subject || parent.Kind != "key" || parent.RevokedAt != null || parent.ExpiresAt <= DateTime.UtcNow || parent.Scopes != key.Scopes) return null;
        }
        key.LastUsedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return key;
    }
}
