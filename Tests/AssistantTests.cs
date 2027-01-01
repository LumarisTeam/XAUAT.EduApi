using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using XAUAT.EduApi.Controllers.V1;
using XAUAT.EduApi.Services;

namespace XAUAT.EduApi.Tests;

public class AssistantTests
{
    [Theory]
    [InlineData(UserDataScopes.Courses)]
    [InlineData(UserDataScopes.Scores)]
    [InlineData(UserDataScopes.Program)]
    [InlineData(AssistantGrants.Rooms)]
    public void AcademicGrant_AllowsOnlyOneRead(string scope)
    {
        var registry = new AssistantGrants();
        var session = new AssistantGrants.Session("fixture", "1", "worker", AssistantGrants.Academic, default);
        var key = registry.Issue(session);
        Assert.Same(session, registry.Consume(key, "worker", scope));
        Assert.Null(registry.Consume(key, "worker", UserDataScopes.Exams));
        Assert.Null(registry.Consume(registry.Issue(session), "worker", UserDataScopes.ExamSeats));
    }

    [Fact]
    public void Grant_IsSingleUseAndRequestBound()
    {
        var registry = new AssistantGrants();
        using var request = new CancellationTokenSource();
        var a = new AssistantGrants.Session("fixture-a", "1", "worker", UserDataScopes.Exams, request.Token);
        var b = new AssistantGrants.Session("fixture-b", "2", "worker", UserDataScopes.Exams, request.Token);
        var first = registry.Issue(a);
        var second = registry.Issue(b);
        Assert.Same(b, registry.Consume(second, "worker", UserDataScopes.Exams));
        Assert.Null(registry.Consume(second, "worker", UserDataScopes.Exams));
        Assert.Same(a, registry.Consume(first, "worker", UserDataScopes.Exams));
        Assert.Null(registry.Consume(registry.Issue(a), "another", UserDataScopes.Exams));
        Assert.Null(registry.Consume(registry.Issue(a), "worker", UserDataScopes.Scores));
        Assert.Null(registry.Consume(registry.Issue(new("fixture", "3", "worker", UserDataScopes.Exams, default)
        { Expires = DateTimeOffset.UtcNow.AddSeconds(-1) }), "worker", UserDataScopes.Exams));
        request.Cancel();
        Assert.Null(registry.Consume(registry.Issue(a), "worker", UserDataScopes.Exams));
    }

    [Theory]
    [InlineData("""{"message":"考试","studentId":"1"}""")]
    [InlineData("""{"message":"考试","context":{"wikiTopic":""}}""")]
    [InlineData("""{"message":" "}""")]
    public void InvalidBody_IsRejected(string body) =>
        Assert.Throws<JsonException>(() => AssistantController.Payload(Encoding.UTF8.GetBytes(body)));

    [Fact]
    public async Task Proxy_FlushesBeforeCompletionAndStopsOnCancellation()
    {
        var upstream = new Pipe();
        var downstream = new Pipe();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var task = AssistantController.Forward(upstream.Reader.AsStream(), downstream.Writer.AsStream(), deadline.Token);
        await upstream.Writer.WriteAsync("event: text\n\n"u8.ToArray());
        var first = await downstream.Reader.ReadAsync(deadline.Token);
        Assert.Equal(13, first.Buffer.Length);
        Assert.False(task.IsCompleted);
        deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }
}
