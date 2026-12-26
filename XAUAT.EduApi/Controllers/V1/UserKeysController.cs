using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using EduApi.Data;
using EduApi.Data.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Services;
namespace XAUAT.EduApi.Controllers.V1;

[ApiController, Route("v1"), EnableRateLimiting(UserKeyExtensions.ManagementPolicy)]
public class UserKeysController(UserAccessService keys, IDbContextFactory<EduContext> factory,
    [FromKeyedServices(UserKeyProtectionProvider.ServiceKey)] IDataProtectionProvider protection, ICookieCodeService identity, ITestAccountResolver testAccounts,
    ICourseService courses, IExamService exams, CalendarService calendar, ILogger<UserKeysController> logger) : ControllerBase
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    string Bearer => Request.GetBearerToken();
    IActionResult ManagementSessionExpired() => Unauthorized(new { error = "management_session_expired" });
    IActionResult SchoolSessionExpired() => Unauthorized(new { error = "school_session_expired" });
    IActionResult UpstreamUnavailable(Exception ex)
    {
        logger.LogWarning(ex, "用户密钥接口访问教务系统失败: {Path}", Request.Path);
        return StatusCode(503, new { error = "upstream_unavailable" });
    }
    IActionResult ServiceUnauthorized()
    {
        logger.LogWarning("内部接口的服务凭据无效，请核对本服务的 LUMINOUS_INTERNAL_TOKEN 与 Luminous 的 LUMINOUS_SCHOOL_TOKENS 中本校的值: {Path}", Request.Path);
        return StatusCode(403, new { error = "service_unauthorized" });
    }
    // School rate limits keep the shared 429 response written by the error middleware.
    static bool IsUpstreamFailure(Exception ex) => ex is not (RateLimitException or StudentCooldownException);
    // SQLite returns UTC values without a kind, which would serialize without an offset.
    static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    static DateTime? Utc(DateTime? value) => value is { } time ? Utc(time) : null;
    object Metadata(UserAccessRecord k) => new { k.Id, k.Name, k.Purpose, scopes = k.Scopes.Split(' '), CreatedAt = Utc(k.CreatedAt), ExpiresAt = Utc(k.ExpiresAt), RevokedAt = Utc(k.RevokedAt), LastUsedAt = Utc(k.LastUsedAt) };
    public record SessionRequest(string? Cookie);
    public record CreateRequest(string Name, string Purpose, string[] Scopes, int ExpiresInDays, string OperationId = "");
    public record TokenRequest(string Token);
    public record Snapshot(List<CourseActivity> Courses, ExamResponse Exams, byte[] Ics, DateTime SyncedAt);

    sealed record SchoolAccount(string Student, string Subject);
    /// Null means that the school does not recognise the cookie.
    async Task<SchoolAccount?> Identify(string? cookie, bool refresh = false)
    {
        if (string.IsNullOrWhiteSpace(cookie) || cookie.Length > 8192 || cookie.Any(c => c is < ' ' or > '~')) return null;
        if (testAccounts.IsTestAccount(cookie: cookie))
        {
            // Kept apart from real students, whose record IDs could coincide with the configured one.
            var testStudent = testAccounts.CreateLoginResponse().StudentId;
            return new SchoolAccount(testStudent, "xauat:test:" + testStudent);
        }
        string student;
        try { student = await identity.ResolveCode(cookie, refresh); }
        catch (UnAuthenticationError) { return null; }
        var ids = student.Split(',');
        return ids.All(s => s.Length > 0 && s.All(char.IsAsciiDigit)) ? new SchoolAccount(student, UserAccessService.StudentSubject(ids)) : null;
    }

    [HttpPost("me/keys/session"), EnableRateLimiting(UserKeyExtensions.SessionPolicy)]
    public async Task<IActionResult> Session(SessionRequest input)
    {
        Response.Headers.CacheControl = "no-store";
        SchoolAccount? account;
        try { account = await Identify(input.Cookie); }
        catch (Exception ex) when (IsUpstreamFailure(ex)) { return UpstreamUnavailable(ex); }
        if (account == null) return SchoolSessionExpired();
        var moved = await keys.AdoptOverlappingSubjects(account.Subject);
        if (moved > 0) logger.LogInformation("账号的学籍集合已变化，{Count} 个用户密钥转到新的主体", moved);
        var issued = await keys.Issue(account.Subject, "session", "", "", TimeSpan.FromMinutes(10));
        return Ok(new { token = issued.Token, subject = account.Subject, expiresAt = issued.Record.ExpiresAt });
    }
    [HttpGet("me/keys")]
    public async Task<IActionResult> List()
    {
        Response.Headers.CacheControl = "no-store";
        var session = await keys.Validate(Bearer, "session");
        if (session == null) return ManagementSessionExpired();
        await using var db = await factory.CreateDbContextAsync();
        var records = await db.UserAccessRecords.Where(k => k.Subject == session.Subject && (k.Purpose == "mcp" || k.Purpose == "cal")).OrderByDescending(k => k.CreatedAt).ToListAsync();
        return Ok(records.Select(Metadata));
    }
    [HttpPost("me/keys/{id}/reveal")]
    public async Task<IActionResult> Reveal(string id)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
        var session = await keys.Validate(Bearer, "session");
        if (session == null) return ManagementSessionExpired();
        try
        {
            var token = await keys.Reveal(session.Subject, id, protection.CreateProtector("user-key-creation-replay-v1"));
            logger.LogInformation("用户查看密钥 {KeyId}", id);
            return Ok(new { token });
        }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (InvalidOperationException ex) when (ex.Message == "secret_not_retained")
        {
            return StatusCode(410, new { error = "secret_not_retained" });
        }
        catch (JsonException) { return StatusCode(503, new { error = "key_decryption_unavailable" }); }
        catch (CryptographicException)
        {
            return StatusCode(503, new { error = "key_decryption_unavailable" });
        }
    }
    [HttpPost("me/keys/{id}/restore")]
    public async Task<IActionResult> Restore(string id, TokenRequest input)
    {
        Response.Headers.CacheControl = "no-store";
        var session = await keys.Validate(Bearer, "session");
        if (session == null) return ManagementSessionExpired();
        try
        {
            await keys.RestoreLegacySecret(session.Subject, id, input.Token, protection.CreateProtector("user-key-creation-replay-v1"));
            logger.LogInformation("用户恢复密钥的加密副本 {KeyId}", id);
            return NoContent();
        }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (ArgumentException) { return BadRequest(new { error = "key_mismatch" }); }
    }
    [HttpPost("me/keys")]
    public async Task<IActionResult> Create(CreateRequest input)
    {
        Response.Headers.CacheControl = "no-store";
        var session = await keys.Validate(Bearer, "session");
        if (session == null) return ManagementSessionExpired();
        if (!Guid.TryParseExact(input.OperationId, "N", out _)) return BadRequest(new { error = "invalid_operation_id" });
        var scopes = input.Scopes ?? [];
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 80 || input.ExpiresInDays < 1 || input.ExpiresInDays > 365 ||
            (input.Purpose != "mcp" && input.Purpose != "cal") || scopes.Length == 0 ||
            scopes.Any(s => !(input.Purpose == "cal" ? s == "calendar:read" : s is "courses:read" or "exams:read"))) return BadRequest(new { error = "invalid_request" });
        try
        {
            var issued = await keys.CreateOnce(session.Subject, input.OperationId, input.Purpose, input.Name.Trim(), string.Join(' ', scopes.Distinct().Order()), input.ExpiresInDays, protection.CreateProtector("user-key-creation-replay-v1"), requireSnapshot: true);
            return Ok(new { key = Metadata(issued.Record), token = issued.Token, replayed = issued.Replayed });
        }
        catch (InvalidOperationException ex) when (ex.Message is "idempotency_conflict" or "sync_required")
        {
            return Conflict(new { error = ex.Message });
        }
    }
    [HttpDelete("me/keys/{id}")]
    public async Task<IActionResult> Revoke(string id)
    {
        var session = await keys.Validate(Bearer, "session");
        if (session == null) return ManagementSessionExpired();
        await using var db = await factory.CreateDbContextAsync();
        var key = await db.UserAccessRecords.SingleOrDefaultAsync(k => k.Id == id && k.Subject == session.Subject && (k.Purpose == "mcp" || k.Purpose == "cal"));
        if (key == null) return NotFound();
        key.RevokedAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync();
        if (!await db.UserAccessRecords.AnyAsync(k => k.Subject == session.Subject && (k.Purpose == "mcp" || k.Purpose == "cal") && k.RevokedAt == null && k.ExpiresAt > DateTime.UtcNow))
            await db.UserAccessRecords.Where(k => k.Subject == session.Subject && k.Purpose == "snapshot").ExecuteDeleteAsync();
        return NoContent();
    }
    [HttpDelete("me/keys")]
    public async Task<IActionResult> RevokeAll()
    {
        var session = await keys.Validate(Bearer, "session");
        if (session == null) return ManagementSessionExpired();
        await using var db = await factory.CreateDbContextAsync();
        var records = await db.UserAccessRecords.Where(k => k.Subject == session.Subject && (k.Purpose == "mcp" || k.Purpose == "cal")).ToListAsync();
        foreach (var key in records) key.RevokedAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync();
        await db.UserAccessRecords.Where(k => k.Subject == session.Subject && k.Purpose == "snapshot").ExecuteDeleteAsync();
        return NoContent();
    }
    [HttpPost("me/sync")]
    public async Task<IActionResult> Sync(SessionRequest input)
    {
        var session = await keys.Validate(Bearer, "session");
        if (session == null) return ManagementSessionExpired();
        SchoolAccount? account;
        try { account = await Identify(input.Cookie); }
        catch (Exception ex) when (IsUpstreamFailure(ex)) { return UpstreamUnavailable(ex); }
        if (account == null) return SchoolSessionExpired();
        // Another account, or the same one with a changed ID set: both need a new management session.
        if (session.Subject != account.Subject) return ManagementSessionExpired();
        List<CourseActivity> courseData;
        ExamResponse examData;
        try
        {
            courseData = await courses.GetCoursesAsync(account.Student, input.Cookie!);
            examData = await exams.GetConfirmedExamArrangementsAsync(input.Cookie!, account.Student);
        }
        catch (UnAuthenticationError) { return SchoolSessionExpired(); }
        catch (Exception ex) when (IsUpstreamFailure(ex))
        {
            // An expired session can also end on a login page that the parsers reject as bad data.
            // The identity may be cached, so ask the school again before blaming the upstream.
            if (ex is not (HttpRequestException or OperationCanceledException) && await SessionLost(input.Cookie)) return SchoolSessionExpired();
            return UpstreamUnavailable(ex);
        }
        examData = JsonSerializer.Deserialize<ExamResponse>(JsonSerializer.Serialize(examData, Json), Json)!;
        foreach (var exam in examData.Exams) exam.Seat = "";
        var snapshot = new Snapshot(courseData, examData, calendar.Render(courseData, examData, null), DateTime.UtcNow);
        await keys.SaveSnapshot(session.Subject, JsonSerializer.Serialize(snapshot, Json), TimeSpan.FromDays(30));
        return Ok(new { snapshot.SyncedAt });
    }
    async Task<bool> SessionLost(string? cookie)
    {
        try { return await Identify(cookie, refresh: true) == null; }
        catch (Exception) { return false; }
    }
    [HttpGet("me/sync")]
    public async Task<IActionResult> SyncStatus()
    {
        Response.Headers.CacheControl = "no-store";
        var session = await keys.Validate(Bearer, "session");
        if (session == null) return ManagementSessionExpired();
        await using var db = await factory.CreateDbContextAsync();
        var record = await db.UserAccessRecords.SingleOrDefaultAsync(k => k.Subject == session.Subject && k.Purpose == "snapshot" && k.ExpiresAt > DateTime.UtcNow);
        return Ok(new
        {
            syncedAt = record == null ? (DateTime?)null : JsonSerializer.Deserialize<Snapshot>(record.Payload, Json)!.SyncedAt,
            expiresAt = Utc(record?.ExpiresAt)
        });
    }
    [HttpGet("calendar/feed.ics"), EnableRateLimiting(UserKeyExtensions.FeedPolicy)]
    public async Task<IActionResult> Feed(string token)
    {
        Response.Headers.CacheControl = "no-store";
        var key = await keys.Validate(token, "cal");
        if (key == null || !UserAccessService.HasScope(key, "calendar:read")) return Unauthorized();
        var data = await Read(key.Subject);
        if (data == null) { Response.Headers.RetryAfter = "3600"; return StatusCode(503); }
        return File(data.Ics, "text/calendar; charset=utf-8");
    }
    [HttpPost("internal/mcp/introspect"), EnableRateLimiting(UserKeyExtensions.InternalPolicy)]
    public async Task<IActionResult> Introspect(TokenRequest input)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Request.HasValidServiceCredential()) return ServiceUnauthorized();
        var key = await keys.Validate(input.Token, "mcp");
        if (key == null) return Unauthorized(new { error = "invalid_key" });
        var grant = await keys.Issue(key.Subject, "grant", "", key.Scopes, TimeSpan.FromSeconds(30), key.Id);
        return Ok(new { scopes = key.Scopes.Split(' '), grant = grant.Token });
    }
    [HttpGet("internal/me/{resource}"), EnableRateLimiting(UserKeyExtensions.InternalPolicy)]
    public async Task<IActionResult> Data(string resource)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Request.HasValidServiceCredential()) return ServiceUnauthorized();
        var key = await keys.Validate(Bearer, "grant");
        if (key == null) return Unauthorized(new { error = "invalid_grant" });
        if (resource is not ("courses" or "exams") || !UserAccessService.HasScope(key, resource + ":read")) return StatusCode(403, new { error = "insufficient_scope" });
        var data = await Read(key.Subject);
        if (data == null) return Conflict(new { error = "sync_required" });
        return Ok(new { data.SyncedAt, data = resource == "courses" ? (object)data.Courses : data.Exams });
    }
    async Task<Snapshot?> Read(string subject)
    {
        await using var db = await factory.CreateDbContextAsync();
        if (!await db.UserAccessRecords.AnyAsync(k => k.Subject == subject && (k.Purpose == "mcp" || k.Purpose == "cal") && k.RevokedAt == null && k.ExpiresAt > DateTime.UtcNow)) return null;
        var record = await db.UserAccessRecords.SingleOrDefaultAsync(k => k.Subject == subject && k.Purpose == "snapshot");
        return record == null || record.ExpiresAt <= DateTime.UtcNow ? null : JsonSerializer.Deserialize<Snapshot>(record.Payload, Json);
    }
}
