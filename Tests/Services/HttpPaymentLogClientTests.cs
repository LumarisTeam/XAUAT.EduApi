using System.Net;
using System.Text;
using Moq;
using Moq.Protected;
using XAUAT.EduApi.Exceptions;
using XAUAT.EduApi.Services;

namespace XAUAT.EduApi.Tests.Services;

public class HttpPaymentLogClientTests
{
    private const string BaseAddress = "http://paymentapi.test";

    [Fact]
    public async Task QueryAsync_ShouldForwardQueryAndToken_AndParseCamelCaseResponse()
    {
        const string body = """
            {"page":2,"pageSize":10,"total":11,"totalPages":2,"items":[
              {"timestamp":"2026-12-01T10:00:00+00:00","level":"Warning","message":"登录超时",
               "source":"XAUAT.PaymentAPI.Services.PaymentService","exception":null}]}
            """;
        string? path = null;
        string? token = null;
        var client = CreateClient(HttpStatusCode.OK, body, request =>
        {
            path = request.RequestUri?.PathAndQuery;
            token = request.Headers.TryGetValues("X-Log-Token", out var values) ? values.Single() : null;
        });

        var page = await client.QueryAsync(2, 10, "Warning", "abc def", "log-token");

        Assert.Equal("/logs?page=2&pageSize=10&level=Warning&search=abc%20def", path);
        Assert.Equal("log-token", token);
        Assert.Equal(2, page.Page);
        Assert.Equal(11, page.Total);
        var item = Assert.Single(page.Items);
        Assert.Equal("登录超时", item.Message);
        Assert.Equal("Warning", item.Level);
    }

    [Fact]
    public async Task QueryAsync_ShouldOmitTokenHeader_WhenTokenMissing()
    {
        string? token = null;
        var client = CreateClient(HttpStatusCode.OK, """{"page":1,"pageSize":50,"total":0,"totalPages":0,"items":[]}""",
            request => token = request.Headers.Contains("X-Log-Token") ? "present" : null);

        await client.QueryAsync(1, 50, null, null, null);

        Assert.Null(token);
    }

    [Fact]
    public async Task QueryAsync_ShouldMapUnauthorizedTo401()
    {
        var client = CreateClient(HttpStatusCode.Unauthorized, "unauthorized");

        var ex = await Assert.ThrowsAsync<PaymentLogQueryException>(
            () => client.QueryAsync(1, 50, null, null, "wrong"));

        Assert.Equal(401, ex.StatusCode);
        Assert.Contains("LOG_VIEW_TOKEN", ex.Message);
    }

    [Fact]
    public async Task QueryAsync_ShouldMapOtherFailuresTo502()
    {
        var client = CreateClient(HttpStatusCode.InternalServerError, "boom");

        var ex = await Assert.ThrowsAsync<PaymentLogQueryException>(
            () => client.QueryAsync(1, 50, null, null, "token"));

        Assert.Equal(502, ex.StatusCode);
    }

    [Fact]
    public async Task QueryAsync_ShouldMapConnectionFailureTo502()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Connection refused"));
        var client = new HttpPaymentLogClient(new HttpClient(handler.Object) { BaseAddress = new Uri(BaseAddress) });

        var ex = await Assert.ThrowsAsync<PaymentLogQueryException>(
            () => client.QueryAsync(1, 50, null, null, null));

        Assert.Equal(502, ex.StatusCode);
        Assert.StartsWith("无法连接 PaymentAPI 日志接口", ex.Message);
    }

    private static HttpPaymentLogClient CreateClient(
        HttpStatusCode statusCode,
        string body,
        Action<HttpRequestMessage>? onRequest = null)
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((request, _) =>
            {
                onRequest?.Invoke(request);
                return Task.FromResult(new HttpResponseMessage(statusCode)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                });
            });

        return new HttpPaymentLogClient(new HttpClient(handler.Object) { BaseAddress = new Uri(BaseAddress) });
    }
}
