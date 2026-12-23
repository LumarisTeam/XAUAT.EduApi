using System.Text.Json;
using Microsoft.Data.Sqlite;
using Serilog;
using Serilog.Configuration;
using Serilog.Core;
using Serilog.Events;
using XAUAT.EduApi.Logging;

namespace XAUAT.EduApi.Tests.Logging;

public sealed class LogStoreTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("eduapi-logs-").FullName;

    // 子目录刻意不预先创建：存储要自己建。
    private string DatabasePath => Path.Combine(_directory, "logs", "logs.db");

    public void Dispose()
    {
        // 连接池会占住文件句柄，Windows 上不清就删不掉目录。
        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            SqliteConnection.ClearPool(connection);
        }

        Directory.Delete(_directory, true);
    }

    [Fact]
    public void Query_ShouldSortAndPageEntries()
    {
        var store = CreateStore();
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        // 乱序写入，确认按时间而不是写入顺序排
        store.Add([Entry("third", at: start.AddSeconds(2)), Entry("first", at: start), Entry("second", at: start.AddSeconds(1))]);

        Assert.Equal(["third", "second", "first"], Messages(store));
        Assert.Equal("second", Assert.Single(store.Query(2, 1)).Message);
        Assert.Empty(store.Query(int.MaxValue, 200));
        Assert.Equal(3, store.Count());
    }

    [Fact]
    public void Query_ShouldFilterByMinimumLevelAndSearch()
    {
        var store = CreateStore();
        store.Add([
            Entry("info", "Information"),
            Entry("warn", "Warning", source: "My.Service"),
            Entry("failure", "Error", exception: "System.TimeoutException: 超时"),
            Entry("crash", "Fatal")
        ]);

        Assert.Equal(3, store.Count(LogEventLevel.Warning));
        Assert.Equal("failure", Assert.Single(store.Query(1, 10, search: "FAIL")).Message);
        Assert.Equal("warn", Assert.Single(store.Query(1, 10, search: "my.service")).Message);
        Assert.Equal("failure", Assert.Single(store.Query(1, 10, LogEventLevel.Error, "超时")).Message);
        Assert.Equal(0, store.Count(LogEventLevel.Fatal, "fail"));
    }

    [Theory]
    [InlineData("100%", "at 100% now")]
    [InlineData("a_b", "a_b")]
    [InlineData(@"c:\x", @"c:\x")]
    [InlineData("' OR 1=1 --", "say ' OR 1=1 --")]
    public void Query_ShouldTreatSearchAsLiteral(string search, string expected)
    {
        var store = CreateStore();
        store.Add([Entry("at 1000 now"), Entry("aXb"), Entry("c:/x"), Entry(expected)]);

        Assert.Equal(expected, Assert.Single(store.Query(1, 10, search: search)).Message);
    }

    [Fact]
    public void Entries_ShouldSurviveReopen()
    {
        var entry = new LogEntry(DateTimeOffset.Now, "Error", "多行\n消息", "My.Service", "boom", "{\"a\":1}");
        CreateStore().Add([entry]);

        Assert.Equal(entry, Assert.Single(CreateStore().Query(1, 10)));
    }

    [Fact]
    public void Add_ShouldRemoveExpiredEntries()
    {
        var store = CreateStore(retention: TimeSpan.FromDays(31));
        store.Add([Entry("expired", at: DateTimeOffset.UtcNow.AddDays(-32)), Entry("kept", at: DateTimeOffset.UtcNow.AddDays(-30))]);

        Assert.Equal(["kept"], Messages(store));
    }

    [Fact]
    public void Add_ShouldKeepNewestEntries_WhenOverLimit()
    {
        var store = CreateStore(maxEntries: 2);
        var now = DateTimeOffset.UtcNow;
        store.Add([Entry("old", at: now.AddSeconds(-2)), Entry("mid", at: now.AddSeconds(-1)), Entry("new", at: now)]);

        Assert.Equal(["new", "mid"], Messages(store));
    }

    [Fact]
    public void Sink_ShouldPersistEverythingOnDispose()
    {
        using (var logger = new LoggerConfiguration()
                   .WriteTo.Sink(new LogStoreSink(CreateStore()), new BatchingOptions
                   {
                       // 间隔拉长到测试时间之外：落库只能来自 Dispose 的刷出。
                       BufferingTimeLimit = TimeSpan.FromMinutes(10),
                       EagerlyEmitFirstEvent = false
                   })
                   .CreateLogger())
        {
            logger.ForContext(Constants.SourceContextPropertyName, "My.Service")
                .ForContext("RequestPath", "/v1/course")
                .Error(new InvalidOperationException("boom"), "失败 {Code}", 42);
        }

        var entry = Assert.Single(CreateStore().Query(1, 10));
        Assert.Equal("失败 42", entry.Message);
        Assert.Equal("Error", entry.Level);
        Assert.Equal("My.Service", entry.Source);
        Assert.Contains("System.InvalidOperationException: boom", entry.Exception);

        using var properties = JsonDocument.Parse(entry.Properties!);
        Assert.Equal("/v1/course", properties.RootElement.GetProperty("RequestPath").GetString());
        // /Logs 的响应形状与 PaymentAPI 共用，属性只落库、不外露。
        Assert.DoesNotContain("RequestPath", JsonSerializer.Serialize(entry));
    }

    [Fact]
    public void UnwritableLocation_ShouldNotBreakLogging()
    {
        var blocker = Path.Combine(_directory, "blocker");
        File.WriteAllText(blocker, "");
        // 父路径是个文件，目录必然建不出来
        var store = new SqliteLogStore(Path.Combine(blocker, "logs.db"));

        using var logger = new LoggerConfiguration()
            .WriteTo.Sink(new LogStoreSink(store), new BatchingOptions { RetryTimeLimit = TimeSpan.Zero })
            .CreateLogger();

        Assert.Null(Record.Exception(() => logger.Error("still running")));
    }

    private SqliteLogStore CreateStore(TimeSpan? retention = null, int maxEntries = 1000) =>
        new(DatabasePath, retention, maxEntries);

    private static IEnumerable<string> Messages(ILogStore store) => store.Query(1, 100).Select(x => x.Message);

    private static LogEntry Entry(string message, string level = "Information", string? source = null,
        string? exception = null, DateTimeOffset? at = null) =>
        new(at ?? DateTimeOffset.UtcNow, level, message, source, exception);
}
