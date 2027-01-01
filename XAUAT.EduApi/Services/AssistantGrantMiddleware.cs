namespace XAUAT.EduApi.Services;

[AttributeUsage(AttributeTargets.Method)]
public sealed class AssistantReadAttribute(string scope) : Attribute
{
    public string Scope { get; } = scope;
}

public sealed class AssistantGrantMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, IConfiguration config, AssistantGrants grants)
    {
        var read = context.GetEndpoint()?.Metadata.GetMetadata<AssistantReadAttribute>();
        var request = context.Request;
        var headers = request.Headers;
        if (!headers.ContainsKey("X-Assistant-Service") && (read == null || !headers.ContainsKey("Authorization")))
        {
            await next(context);
            return;
        }

        context.Response.Headers.CacheControl = "no-store";
        var service = config["Assistant:CallbackKey"];
        var internalHttp = config.GetValue<bool>("Assistant:AllowInternalHttp");
        if (read == null || !HttpMethods.IsGet(request.Method) ||
            (internalHttp ? request.Host.Value != "xauat-eduapi:8080" : !request.IsHttps) ||
            !config.GetValue<bool>("Assistant:Enabled") || !config.GetValue<bool>("Assistant:Undergraduate") ||
            string.IsNullOrWhiteSpace(service) || headers["X-Assistant-Service"].ToString() != service)
        {
            await Reject(context, 403, "forbidden");
            return;
        }
        if (request.QueryString.HasValue || headers.ContainsKey("Cookie") ||
            headers.ContainsKey("xauat") || headers.ContainsKey("x-loginMode"))
        {
            await Reject(context, 400, "invalid_request");
            return;
        }

        var auth = headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.Ordinal) ||
            grants.Consume(auth[7..], service, read.Scope) is not { } session)
        {
            await Reject(context, 401, "invalid_grant");
            return;
        }

        context.Features.Set(session);
        await next(context);
    }

    static Task Reject(HttpContext context, int status, string code)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { code });
    }
}
