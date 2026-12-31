using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Interfaces;
using XAUAT.EduApi.Services;

namespace XAUAT.EduApi.Controllers.V1;

[Route("v1")]
public sealed class AssistantController(IConfiguration config, AssistantGrants grants, IHttpClientFactory clients,
    ICookieCodeService identity, ITestAccountResolver tests, IExamService exams) : ControllerBase
{
    const string InternalChatUrl = "http://xauat-data-ai:8080/v1/chat";
    bool InternalHttp => string.Equals(config["Assistant:AllowInternalHttp"], "true", StringComparison.OrdinalIgnoreCase);

    Uri? ChatEndpoint()
    {
        var raw = config["Assistant:ChatUrl"];
        // Compare the original string before URI normalization can hide path segments.
        if (InternalHttp) return raw == InternalChatUrl ? new Uri(InternalChatUrl) : null;
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == ""
            ? uri : null;
    }

    string? Callback => config["Assistant:CallbackKey"];
    bool Enabled => config.GetValue<bool>("Assistant:Enabled");
    bool Personal => config.GetValue<bool>("Assistant:Undergraduate");
    IActionResult Fail(int status, string code)
    {
        if (status == 429) Response.Headers.RetryAfter = "1";
        return StatusCode(status, new { code });
    }

    static string Field(JsonElement value, int limit)
    {
        if (value.ValueKind != JsonValueKind.String) throw new JsonException();
        var text = value.GetString()!.Trim();
        if (text.Length == 0 || text.EnumerateRunes().Count() > limit ||
            text.Any(c => char.IsControl(c) && c != '\n')) throw new JsonException();
        return text;
    }

    public static byte[] Payload(ReadOnlyMemory<byte> bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("message", out var raw) ||
            root.EnumerateObject().Any(p => p.Name is not ("message" or "context"))) throw new JsonException();
        var message = Field(raw, 1000);
        var result = new Dictionary<string, object> { ["message"] = message };
        if (root.TryGetProperty("context", out var context))
        {
            if (context.ValueKind != JsonValueKind.Object || context.EnumerateObject().Any(p => p.Name != "wikiTopic"))
                throw new JsonException();
            if (context.TryGetProperty("wikiTopic", out var topic))
                result["context"] = new { wikiTopic = Field(topic, 64) };
        }
        return JsonSerializer.SerializeToUtf8Bytes(result, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    async Task<(string Access, string? Grant)> AuthorizeAsync(CancellationToken token)
    {
        if (!Request.TryGetEduSystemMode(out var mode) || mode != EduSystemMode.Undergraduate || !Personal)
            return ("exam_disabled", null);
        var cookie = Request.GetEduAuthCookie();
        if (string.IsNullOrWhiteSpace(cookie) || cookie.Length > 8192 || cookie.Any(c => c is < ' ' or > '~'))
            return ("login_required", null);
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(4));
            var student = tests.IsTestAccount(cookie: cookie) ? tests.CreateLoginResponse().StudentId :
                await identity.ResolveLiveAsync(cookie, budget.Token);
            if (student.Split(',').Any(id => id.Length == 0 || !id.All(char.IsAsciiDigit)))
                return ("exam_unavailable", null);
            return ("granted", grants.Issue(new(cookie, student, Callback!, token)));
        }
        catch (UnAuthenticationError) { return ("login_required", null); }
        catch (Exception) { return ("exam_unavailable", null); }
    }

    [Route("assistant/chat"), Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("AssistantChat")]
    public async Task<IActionResult> Chat()
    {
        Response.Headers.CacheControl = "no-store, no-transform";
        if (!HttpMethods.IsPost(Request.Method)) return Fail(405, "method_not_allowed");
        if (!Enabled || ChatEndpoint() is not { } url ||
            string.IsNullOrWhiteSpace(Callback) || string.IsNullOrWhiteSpace(config["Assistant:ChatKey"]) ||
            Callback == config["Assistant:ChatKey"]) return Fail(503, "unavailable");
        if (Request.QueryString.HasValue) return Fail(400, "invalid_request");
        if (!MediaTypeHeaderValue.TryParse(Request.ContentType, out var type) ||
            !string.Equals(type.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)) return Fail(415, "unsupported_media_type");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(27));
        var token = deadline.Token;
        if (!grants.Slots.Wait(0)) return Fail(429, "busy");
        string? grant = null;
        try
        {
            var buffer = new byte[8193];
            var size = await Request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, token);
            if (size > 8192) return Fail(413, "request_too_large");
            byte[] payload;
            try { payload = Payload(buffer.AsMemory(0, size)); }
            catch (JsonException) { return Fail(400, "invalid_request"); }
            var auth = await AuthorizeAsync(token);
            grant = auth.Grant;
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(payload) };
            req.Content.Headers.ContentType = new("application/json");
            req.Headers.Accept.ParseAdd("text/event-stream");
            req.Headers.Add("X-Assistant-Service", config["Assistant:ChatKey"]);
            req.Headers.Add("X-Assistant-Access", auth.Access);
            if (grant != null) req.Headers.Authorization = new("Bearer", grant);
            using var client = clients.CreateClient("AssistantChat");
            using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)res.StatusCode == 504) return Fail(504, "timeout");
            if ((int)res.StatusCode == 503) return Fail(503, "unavailable");
            if ((int)res.StatusCode == 429) return Fail(429, "busy");
            if ((int)res.StatusCode != 200 || res.Content.Headers.ContentType?.MediaType != "text/event-stream")
                return Fail(502, "upstream_error");
            Response.ContentType = "text/event-stream; charset=utf-8";
            Response.Headers["X-Accel-Buffering"] = "no";
            HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            await using var stream = await res.Content.ReadAsStreamAsync(token);
            await Forward(stream, Response.Body, token);
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            if (Response.HasStarted || HttpContext.RequestAborted.IsCancellationRequested) return new EmptyResult();
            return ex is OperationCanceledException ? Fail(504, "timeout") : Fail(502, "upstream_error");
        }
        finally
        {
            deadline.Cancel();
            if (grant != null) grants.Revoke(grant);
            grants.Slots.Release();
        }
    }

    public static async Task Forward(Stream input, Stream output, CancellationToken token)
    {
        var buffer = new byte[4096];
        int count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, count), token);
            await output.FlushAsync(token);
        }
    }

    [HttpGet("internal/assistant/exams")]
    public async Task<IActionResult> Exams()
    {
        Response.Headers.CacheControl = "no-store";
        if (InternalHttp && Request.Host.Value != "xauat-eduapi:8080") return Fail(403, "forbidden");
        if (!Enabled || !Personal || string.IsNullOrWhiteSpace(Callback) ||
            Request.Headers["X-Assistant-Service"].ToString() != Callback) return Fail(403, "forbidden");
        if (Request.QueryString.HasValue) return Fail(400, "invalid_request");
        var auth = Request.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.Ordinal) || grants.Consume(auth[7..], Callback) is not { } session)
            return Fail(401, "invalid_grant");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(session.Request, HttpContext.RequestAborted);
        try
        {
            var data = await exams.GetLiveAsync(session.Cookie, session.Student, stop.Token);
            if (data.Error != null || data.IsUnconfirmed) return Fail(503, "exam_unavailable");
            var items = data.Exams.Select(item =>
            {
                var (start, end) = ExamService.ParseExamTimeRange(item.Time);
                if (start.Date != end.Date || end <= start || string.IsNullOrWhiteSpace(item.Name) ||
                    string.IsNullOrWhiteSpace(item.Location)) throw new InvalidDataException();
                return new { name = item.Name, time = FormattableString.Invariant($"{start:yyyy-MM-dd HH:mm}-{end:HH:mm}"), location = item.Location };
            }).ToArray();
            return Ok(new { exams = items });
        }
        catch (UnAuthenticationError) { return Fail(401, "school_session_expired"); }
        catch (Exception ex) when (ex is RateLimitException or StudentCooldownException) { return Fail(429, "busy"); }
        catch (Exception) { return Fail(503, "exam_unavailable"); }
    }
}
