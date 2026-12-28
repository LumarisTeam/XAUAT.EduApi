using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using EduApi.Data.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Services;
namespace XAUAT.EduApi.Controllers.V1;

[ApiController, Route("v1"), EnableRateLimiting(UserKeyExtensions.ManagementPolicy)]
public class UserKeysController(UserAccessService keys,
    [FromKeyedServices(UserKeyProtectionProvider.ServiceKey)] IDataProtectionProvider protection, ICookieCodeService identity, ITestAccountResolver testAccounts,
    UserDataSyncService data, ILogger<UserKeysController> logger) : ControllerBase
{
    const string SchoolCookiePurpose = "user-key-school-cookie-v1";
    static readonly TimeSpan SchoolCookieLifetime = TimeSpan.FromDays(30);
    IDataProtector SchoolCookieProtector() => protection.CreateProtector(SchoolCookiePurpose);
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
        logger.LogWarning("内部接口的服务凭据无效，请核对本服务的 LUMINOUS_INTERNAL_TOKEN 与 Luminous 中保存的本校服务凭据: {Path}", Request.Path);
        return StatusCode(403, new { error = "service_unauthorized" });
    }
    // School rate limits keep the shared 429 response written by the error middleware.
    static bool IsUpstreamFailure(Exception ex) => ex is not (RateLimitException or StudentCooldownException);
    // SQLite returns UTC values without a kind, which would serialize without an offset.
    static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    static DateTime? Utc(DateTime? value) => value is { } time ? Utc(time) : null;
    static object Metadata(UserAccessRecord k) => Metadata(new UserAccessService.Description(
        k.Id, k.Subject, k.Kind, k.Name, k.Purpose, k.Scopes, k.CreatedAt, k.ExpiresAt, k.RevokedAt, k.LastUsedAt));
    static object Metadata(UserAccessService.Description k) => new
    {
        k.Id, k.Name, k.Purpose, scopes = k.Scopes.Split(' '),
        CreatedAt = Utc(k.CreatedAt), ExpiresAt = Utc(k.ExpiresAt), RevokedAt = Utc(k.RevokedAt), LastUsedAt = Utc(k.LastUsedAt)
    };

    /// <summary>有效密钥需要的每项数据及其快照时间，没有可用快照的也列出。</summary>
    static object SnapshotStatus(IReadOnlyCollection<UserAccessService.Description> records)
    {
        var now = DateTime.UtcNow;
        var usable = records.Where(k => k.Kind == "snapshot" && k.ExpiresAt > now).ToDictionary(k => k.Scopes);
        var active = records.Where(k => k.Kind == "key" && k.RevokedAt == null && k.ExpiresAt > now).SelectMany(k => k.Scopes.Split(' '));
        return new
        {
            scopes = UserDataScopes.Snapshots(active).Select(scope =>
            {
                var snapshot = usable.GetValueOrDefault(scope);
                return new { scope, syncedAt = Utc(snapshot?.CreatedAt), expiresAt = Utc(snapshot?.ExpiresAt) };
            })
        };
    }
    static object Catalog() => UserDataScopes.All.Select(s => new { s.Scope, s.Name, s.Sensitive, s.Exclusive, s.Requires });
    static object Overview(IReadOnlyCollection<UserAccessService.Description> records) => new
    {
        keys = records.Where(k => k.Kind == "key").Select(Metadata),
        sync = SnapshotStatus(records),
        scopes = Catalog()
    };

    /// <param name="Overview">是否同时返回密钥列表、快照状态和权限目录，省去客户端随后的三个请求。</param>
    public record SessionRequest(string? Cookie, bool Overview = false);
    /// <param name="Scopes">即将创建的密钥需要的权限，与已授权的合并。</param>
    /// <param name="Only">只更新已授权数据中的这几项，用于客户端刚刷新过部分数据时。</param>
    public record SyncRequest(string? Cookie, string[]? Scopes = null, string[]? Only = null);
    /// <param name="Purpose">用户填写的用途说明，不影响权限。</param>
    public record CreateRequest(string Name, string[] Scopes, int ExpiresInDays, string? Purpose = null, string OperationId = "");
    /// <summary>为空的字段保持不变。</summary>
    public record UpdateRequest(string? Name = null, string? Purpose = null, string[]? Scopes = null);
    public record TokenRequest(string Token);
    static bool IsValidName(string? name) => !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 80;
    static bool IsValidPurpose(string? purpose) => (purpose?.Trim().Length ?? 0) <= 200;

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
        var (moved, records) = await keys.OpenAccount(account.Subject, input.Overview);
        if (moved > 0) logger.LogInformation("账号的学籍集合已变化，{Count} 个用户密钥转到新的主体", moved);
        await keys.SaveSchoolCookie(account.Subject, input.Cookie!, SchoolCookieProtector(), SchoolCookieLifetime);
        var issued = await keys.Issue(account.Subject, "session", "", "", TimeSpan.FromMinutes(10));
        if (!input.Overview) return Ok(new { token = issued.Token, subject = account.Subject, expiresAt = issued.Record.ExpiresAt });
        return Ok(new
        {
            token = issued.Token, subject = account.Subject, expiresAt = issued.Record.ExpiresAt,
            overview = Overview(records)
        });
    }
    /// <param name="overview">同时返回快照状态及权限目录。默认仍只返回密钥列表。</param>
    [HttpGet("me/keys")]
    public async Task<IActionResult> List([FromQuery] bool overview = false)
    {
        Response.Headers.CacheControl = "no-store";
        var records = await keys.DescribeForSession(Bearer, snapshots: overview);
        if (records == null) return ManagementSessionExpired();
        return Ok(overview ? Overview(records) : records.Select(Metadata));
    }
    /// <summary>本校可以授予的权限，供客户端列出勾选项。</summary>
    [HttpGet("me/keys/scopes")]
    public async Task<IActionResult> Scopes()
    {
        Response.Headers.CacheControl = "no-store";
        if (await keys.Validate(Bearer, "session") == null) return ManagementSessionExpired();
        return Ok(Catalog());
    }
    [HttpPatch("me/keys/{id}")]
    public async Task<IActionResult> Update(string id, UpdateRequest input)
    {
        Response.Headers.CacheControl = "no-store";
        var session = await keys.Validate(Bearer, "session");
        if (session == null) return ManagementSessionExpired();
        var scopes = input.Scopes == null ? null : UserDataScopes.Normalize(input.Scopes);
        if ((input.Name != null && !IsValidName(input.Name)) || !IsValidPurpose(input.Purpose) || (input.Scopes != null && scopes == null))
            return BadRequest(new { error = "invalid_request" });
        try
        {
            var record = await keys.Update(session.Subject, id, input.Name?.Trim(), input.Purpose?.Trim(), scopes);
            logger.LogInformation("用户修改密钥 {KeyId}，当前权限: {Scopes}", id, record.Scopes);
            return Ok(Metadata(record));
        }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (InvalidOperationException ex) when (ex.Message is "key_inactive" or "scope_exclusive")
        {
            return Conflict(new { error = ex.Message });
        }
    }
    [HttpPost("me/keys/{id}/reveal")]
    public async Task<IActionResult> Reveal(string id)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
        try
        {
            var token = await keys.RevealForSession(Bearer, id, protection.CreateProtector("user-key-creation-replay-v1"));
            if (token == null) return ManagementSessionExpired();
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
        var scopes = UserDataScopes.Normalize(input.Scopes);
        if (!IsValidName(input.Name) || !IsValidPurpose(input.Purpose) || input.ExpiresInDays is < 1 or > 365 || scopes == null)
            return BadRequest(new { error = "invalid_request" });
        try
        {
            var issued = await keys.CreateOnce(session.Subject, input.OperationId, input.Name.Trim(), input.Purpose?.Trim() ?? "", scopes, input.ExpiresInDays, protection.CreateProtector("user-key-creation-replay-v1"), requireSnapshot: true);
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
        return await keys.Revoke(session.Subject, id) ? NoContent() : NotFound();
    }
    [HttpDelete("me/keys")]
    public async Task<IActionResult> RevokeAll()
    {
        var session = await keys.Validate(Bearer, "session");
        if (session == null) return ManagementSessionExpired();
        await keys.Revoke(session.Subject);
        return NoContent();
    }
    /// <summary>
    /// 更新有效密钥已授权的数据，尽量复用普通查询留下的缓存。
    /// 至少一项成功即返回 200，每项的结果单独列出。
    /// </summary>
    [HttpPost("me/sync")]
    public async Task<IActionResult> Sync(SyncRequest input)
    {
        var session = await keys.Validate(Bearer, "session");
        if (session == null) return ManagementSessionExpired();
        if (input.Scopes != null && UserDataScopes.Normalize(input.Scopes) == null) return BadRequest(new { error = "invalid_request" });
        SchoolAccount? account;
        try { account = await Identify(input.Cookie); }
        catch (Exception ex) when (IsUpstreamFailure(ex)) { return UpstreamUnavailable(ex); }
        if (account == null) return SchoolSessionExpired();
        // Another account, or the same one with a changed ID set: both need a new management session.
        if (session.Subject != account.Subject) return ManagementSessionExpired();
        await keys.SaveSchoolCookie(session.Subject, input.Cookie!, SchoolCookieProtector(), SchoolCookieLifetime);
        var scopes = await keys.ActiveScopes(session.Subject);
        if (input.Only != null) scopes.IntersectWith(input.Only);
        scopes.UnionWith(input.Scopes ?? []);
        IReadOnlyList<ScopeSync> results;
        try { results = await data.SyncAsync(session.Subject, account.Student, input.Cookie!, scopes, () => SessionLost(input.Cookie)); }
        catch (UnAuthenticationError) { return SchoolSessionExpired(); }
        if (results.Count > 0 && results.All(r => r.Error != null)) return StatusCode(503, new { error = "upstream_unavailable" });
        return Ok(new { scopes = results });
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
        var records = await keys.DescribeForSession(Bearer, snapshots: true);
        return records == null ? ManagementSessionExpired() : Ok(SnapshotStatus(records));
    }
    [HttpGet("calendar/feed.ics"), EnableRateLimiting(UserKeyExtensions.FeedPolicy)]
    public async Task<IActionResult> Feed(string token)
    {
        Response.Headers.CacheControl = "no-store";
        var key = await keys.Validate(token, "key");
        if (key == null || !UserAccessService.HasScope(key, UserDataScopes.Calendar)) return Unauthorized();
        var cookie = await keys.ReadSchoolCookie(key.Subject, SchoolCookieProtector());
        var ics = await data.ReadCalendarAsync(key.Subject, cookie);
        if (ics == null) { Response.Headers.RetryAfter = "3600"; return StatusCode(503); }
        return File(ics, "text/calendar; charset=utf-8");
    }
    [HttpPost("internal/mcp/introspect"), EnableRateLimiting(UserKeyExtensions.InternalPolicy)]
    public async Task<IActionResult> Introspect(TokenRequest input)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Request.HasValidServiceCredential()) return ServiceUnauthorized();
        var key = await keys.Validate(input.Token, "key");
        // Calendar keys travel in URLs and are not accepted anywhere else.
        if (key == null || UserDataScopes.IsExclusive(key.Scopes)) return Unauthorized(new { error = "invalid_key" });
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
        var scope = UserDataScopes.All.FirstOrDefault(s => s.Resource == resource && !s.Exclusive);
        if (scope == null || !UserAccessService.HasScope(key, scope.Scope)) return StatusCode(403, new { error = "insufficient_scope" });
        var cookie = await keys.ReadSchoolCookie(key.Subject, SchoolCookieProtector());
        var result = await data.ReadAsync(key.Subject, scope, key, cookie);
        return result == null ? Conflict(new { error = "sync_required" }) : Ok(result);
    }
}
