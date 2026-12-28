using System.Linq.Expressions;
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
        Creation Recover(UserAccessRecord record)
        {
            if (record.Subject != subject || record.Kind != "key") throw new InvalidOperationException("idempotency_conflict");
            var replay = JsonSerializer.Deserialize<Replay>(record.Payload);
            if (replay == null || replay.Fingerprint != fingerprint) throw new InvalidOperationException("idempotency_conflict");
            var ciphertext = record.ProtectedSecret.Length > 0 ? record.ProtectedSecret : replay.Secret;
            var token = record.RevokedAt == null && record.ExpiresAt > DateTime.UtcNow && ciphertext.Length > 0
                ? protector.Unprotect(ciphertext) : null;
            return new Creation(record, token, true);
        }
        // Prioritise a replay, even if its snapshot has since expired. For a new key we only
        // need to know that one requested snapshot exists, never its potentially large payload.
        if (requireSnapshot)
        {
            var needed = UserDataScopes.Snapshots(scopes.Split(' '));
            var match = await db.UserAccessRecords
                .Where(k => k.Id == id || (k.Subject == subject && k.Kind == "snapshot" && needed.Contains(k.Scopes) && k.ExpiresAt > DateTime.UtcNow))
                .OrderByDescending(k => k.Id == id)
                .Select(k => k.Id).FirstOrDefaultAsync();
            if (match == null) throw new InvalidOperationException("sync_required");
            if (match == id) return Recover(await db.UserAccessRecords.SingleAsync(k => k.Id == id));
        }
        else if (await db.UserAccessRecords.FindAsync(id) is { } existing) return Recover(existing);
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
        var oldScopes = record.Scopes;
        if (scopes != null && scopes != oldScopes)
        {
            if (record.RevokedAt != null || record.ExpiresAt <= DateTime.UtcNow) throw new InvalidOperationException("key_inactive");
            // A calendar key already sits in subscription URLs, so it must never gain other data.
            if (UserDataScopes.IsExclusive(oldScopes) || UserDataScopes.IsExclusive(scopes)) throw new InvalidOperationException("scope_exclusive");
            record.Scopes = scopes;
        }
        if (name != null) record.Name = name;
        if (purpose != null) record.Purpose = purpose;
        await db.SaveChangesAsync();
        if (record.Scopes != oldScopes) await DropUnusedSnapshots(subject);
        return record;
    }

    /// Revokes one own key, or all of them when no ID is given. A key that is already revoked keeps
    /// its original time. Returns false when there is no such key.
    public async Task<bool> Revoke(string subject, string? id = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        var now = DateTime.UtcNow;
        var found = await db.UserAccessRecords.Where(k => k.Subject == subject && k.Kind == "key" && (id == null || k.Id == id))
            .ExecuteUpdateAsync(update => update.SetProperty(k => k.RevokedAt, k => k.RevokedAt ?? now));
        if (found > 0) await DropUnusedSnapshots(subject);
        return found > 0;
    }

    /// What the owner may see about a key or a snapshot. Leaves out secrets, digests and payloads,
    /// so listing an account does not transfer its synced data either.
    public sealed record Description(string Id, string Subject, string Kind, string Name, string Purpose, string Scopes,
        DateTime CreatedAt, DateTime ExpiresAt, DateTime? RevokedAt, DateTime? LastUsedAt);

    private static readonly Expression<Func<UserAccessRecord, Description>> DescribeRecord = k =>
        new Description(k.Id, k.Subject, k.Kind, k.Name, k.Purpose, k.Scopes, k.CreatedAt, k.ExpiresAt, k.RevokedAt, k.LastUsedAt);

    private static Task<List<Description>> Describe(IQueryable<UserAccessRecord> records) => records
        .OrderByDescending(k => k.CreatedAt).Select(DescribeRecord).ToListAsync();

    private async Task<List<Description>> Describe(string subject)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await Describe(db.UserAccessRecords.Where(k => k.Subject == subject && (k.Kind == "key" || k.Kind == "snapshot")));
    }

    /// Load a management session and its own rows in a single query. Null means invalid session,
    /// an empty list means a valid session with no matching rows. Check the token before releasing
    /// any data to the caller, including before trying to decrypt a key.
    private async Task<List<T>?> ReadForSession<T>(string token, Expression<Func<UserAccessRecord, bool>> filter,
        Expression<Func<UserAccessRecord, T>> project)
    {
        var id = TokenId(token, "session");
        if (id == null) return null;
        await using var db = await factory.CreateDbContextAsync();
        var rows = db.UserAccessRecords.AsNoTracking().Where(filter);
        var result = await db.UserAccessRecords.AsNoTracking()
            .Where(s => s.Id == id && s.Kind == "session" && s.ParentId == "")
            .Select(s => new
            {
                s.Digest, s.RevokedAt, s.ExpiresAt,
                Items = rows.Where(k => k.Subject == s.Subject).OrderByDescending(k => k.CreatedAt).Select(project).ToList()
            }).SingleOrDefaultAsync();
        if (result == null || !ValidCredential(token, result.Digest, result.RevokedAt, result.ExpiresAt)) return null;
        return result.Items;
    }

    public Task<List<Description>?> DescribeForSession(string token, bool snapshots) =>
        ReadForSession(token, k => k.Kind == "key" || (snapshots && k.Kind == "snapshot"), DescribeRecord);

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
        await db.UserAccessRecords.Where(k => k.Subject == subject && k.Kind == "cookie" && !db.UserAccessRecords.Any(a =>
                a.Subject == subject && a.Kind == "key" && a.RevokedAt == null && a.ExpiresAt > now))
            .ExecuteDeleteAsync();
    }

    public const string SchoolCookieKind = "cookie";
    private static string SchoolCookieId(string subject) => Digest($"{subject}|school-cookie");

    /// <summary>Encrypted copy of the latest school cookie verified by this service.</summary>
    /// <remarks>
    /// Live MCP and calendar reads reuse it so no manual data sync is needed. It is
    /// encrypted with the user-key key ring and never returned to clients.
    /// </remarks>
    public async Task SaveSchoolCookie(string subject, string cookie, IDataProtector protector, TimeSpan ttl)
    {
        var id = SchoolCookieId(subject);
        var now = DateTime.UtcNow;
        var protectedCookie = protector.Protect(cookie);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "UserAccessRecords"
               ("Id", "Subject", "Kind", "Name", "Scopes", "Digest", "ParentId", "ProtectedSecret", "Payload", "CreatedAt", "ExpiresAt")
            VALUES ({id}, {subject}, {SchoolCookieKind}, '', '', '', '', {protectedCookie}, '', {now}, {now.Add(ttl)})
            ON CONFLICT ("Id") DO UPDATE SET
                "ProtectedSecret" = excluded."ProtectedSecret", "CreatedAt" = excluded."CreatedAt", "ExpiresAt" = excluded."ExpiresAt"
            """);
    }

    public async Task<string?> ReadSchoolCookie(string subject, IDataProtector protector)
    {
        await using var db = await factory.CreateDbContextAsync();
        var record = await db.UserAccessRecords.FindAsync(SchoolCookieId(subject));
        if (record == null || record.Kind != SchoolCookieKind || record.ExpiresAt <= DateTime.UtcNow ||
            string.IsNullOrEmpty(record.ProtectedSecret)) return null;
        try
        {
            return protector.Unprotect(record.ProtectedSecret);
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? StudentIdsOf(string subject)
    {
        if (subject.StartsWith(StudentSubjectPrefix, StringComparison.Ordinal))
            return subject[StudentSubjectPrefix.Length..];
        const string testPrefix = "xauat:test:";
        return subject.StartsWith(testPrefix, StringComparison.Ordinal)
            ? subject[testPrefix.Length..]
            : null;
    }

    public async Task<string?> ReadSnapshot(string subject, string scope)
    {
        await using var db = await factory.CreateDbContextAsync();
        var record = await db.UserAccessRecords.FindAsync(SnapshotId(subject, scope));
        return record == null || record.ExpiresAt <= DateTime.UtcNow ? null : record.Payload;
    }

    private static string SnapshotId(string subject, string scope) => Digest($"{subject}|snapshot|{scope}");

    /// SQLite and PostgreSQL both support this atomic upsert. Refresh the cleanup grace period
    /// with the payload, even when two first syncs race or cleanup just removed the row.
    public async Task SaveSnapshot(string subject, string scope, string payload, TimeSpan ttl)
    {
        var id = SnapshotId(subject, scope);
        var now = DateTime.UtcNow;
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "UserAccessRecords"
               ("Id", "Subject", "Kind", "Name", "Scopes", "Digest", "ParentId", "Payload", "CreatedAt", "ExpiresAt")
            VALUES ({id}, {subject}, 'snapshot', '', {scope}, '', '', {payload}, {now}, {now.Add(ttl)})
            ON CONFLICT ("Id") DO UPDATE SET
                "Payload" = excluded."Payload", "CreatedAt" = excluded."CreatedAt", "ExpiresAt" = excluded."ExpiresAt"
            """);
    }

    public const string StudentSubjectPrefix = "xauat:undergraduate:";
    public static string StudentSubject(IEnumerable<string> studentIds) =>
        StudentSubjectPrefix + string.Join(',', studentIds.Distinct().Order(StringComparer.Ordinal));

    /// Reads the keys and snapshots of a subject whose identity was just verified.
    /// The school can add or remove a student record on an existing account. Keys issued under
    /// an overlapping ID set follow the newly verified subject so their owner can still manage
    /// them. The old snapshot is dropped: reads need a sync for the new set first.
    public async Task<(int Moved, List<Description> Records)> OpenAccount(string subject, bool includeOverview = true)
    {
        var ids = subject.StartsWith(StudentSubjectPrefix, StringComparison.Ordinal)
            ? subject[StudentSubjectPrefix.Length..].Split(',') : [];
        if (ids.Length == 0) return (0, includeOverview ? await Describe(subject) : []);

        await using var db = await factory.CreateDbContextAsync();
        // Contains only narrows the candidates. Ownership is decided on exact IDs.
        var records = await Describe(db.UserAccessRecords.Where(k =>
            (k.Kind == "key" || k.Kind == "snapshot") && (includeOverview || k.Subject != subject) &&
            k.Subject.StartsWith(StudentSubjectPrefix) && ids.Any(id => k.Subject.Contains(id))));
        var overlapping = records.Select(k => k.Subject).Distinct()
            .Where(s => s != subject && s.StartsWith(StudentSubjectPrefix, StringComparison.Ordinal) &&
                s[StudentSubjectPrefix.Length..].Split(',').Intersect(ids).Any())
            .ToList();
        if (overlapping.Count == 0) return (0, records.Where(k => k.Subject == subject).ToList());

        int moved;
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            moved = await db.UserAccessRecords.Where(k => overlapping.Contains(k.Subject) && k.Kind == "key")
                .ExecuteUpdateAsync(update => update.SetProperty(k => k.Subject, subject));
            await db.UserAccessRecords.Where(k => overlapping.Contains(k.Subject) && k.Kind != "key").ExecuteDeleteAsync();
            await transaction.CommitAsync();
        }
        return (moved, includeOverview ? await Describe(subject) : []);
    }

    /// A missing key is distinguishable from an expired session only for an authenticated owner.
    public async Task<string?> RevealForSession(string token, string id, IDataProtector protector)
    {
        var records = await ReadForSession(token, k => k.Id == id && k.Kind == "key", k => k);
        if (records == null) return null;
        var record = records.SingleOrDefault() ?? throw new KeyNotFoundException();
        return Reveal(record, protector);
    }

    private static string Reveal(UserAccessRecord record, IDataProtector protector)
    {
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

    private static readonly TimeSpan LastUseResolution = TimeSpan.FromMinutes(1);

    private string? TokenId(string token, string kind)
    {
        var prefix = Prefix(kind);
        if (token.Length > 256 || !token.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var pieces = token[prefix.Length..].Split('.');
        return pieces.Length == 2 ? pieces[0] : null;
    }

    private static bool ValidCredential(string token, string digest, DateTime? revokedAt, DateTime expiresAt) =>
        revokedAt == null && expiresAt > DateTime.UtcNow &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(digest), Encoding.ASCII.GetBytes(Digest(token)));

    public async Task<UserAccessRecord?> Validate(string token, string kind)
    {
        var id = TokenId(token, kind);
        if (id == null) return null;
        await using var db = await factory.CreateDbContextAsync();
        var key = await db.UserAccessRecords.FindAsync(id);
        if (key == null || key.Kind != kind || !ValidCredential(token, key.Digest, key.RevokedAt, key.ExpiresAt)) return null;
        if (key.ParentId.Length > 0)
        {
            var parent = await db.UserAccessRecords.FindAsync(key.ParentId);
            if (parent == null || parent.Subject != key.Subject || parent.Kind != "key" || parent.RevokedAt != null || parent.ExpiresAt <= DateTime.UtcNow || parent.Scopes != key.Scopes) return null;
        }
        // Only keys show their last use, to the minute. Other records would pay for a write nobody reads.
        var now = DateTime.UtcNow;
        if (kind == "key" && (key.LastUsedAt == null || now - key.LastUsedAt >= LastUseResolution))
        {
            key.LastUsedAt = now;
            await db.SaveChangesAsync();
        }
        return key;
    }
}
