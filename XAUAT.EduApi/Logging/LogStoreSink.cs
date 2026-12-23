using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;

namespace XAUAT.EduApi.Logging;

/// <summary>
/// 把日志批量写入 <see cref="ILogStore"/>。由 Serilog 在后台线程按批调用，
/// 请求线程不等磁盘；写入失败由 Serilog 重试，不会影响业务。
/// </summary>
public sealed class LogStoreSink(ILogStore store) : IBatchedLogEventSink
{
    private static readonly MessageTemplateTextFormatter PropertiesFormatter = new("{Properties:j}");

    public Task EmitBatchAsync(IReadOnlyCollection<LogEvent> batch)
    {
        store.Add(batch.Select(ToEntry).ToArray());
        return Task.CompletedTask;
    }

    public Task OnEmptyBatchAsync() => Task.CompletedTask;

    private static LogEntry ToEntry(LogEvent logEvent)
    {
        var source = logEvent.Properties.TryGetValue(Constants.SourceContextPropertyName, out var value) &&
                     value is ScalarValue { Value: string text }
            ? text
            : null;

        using var properties = new StringWriter();
        PropertiesFormatter.Format(logEvent, properties);

        return new LogEntry(
            logEvent.Timestamp,
            logEvent.Level.ToString(),
            logEvent.RenderMessage(),
            source,
            logEvent.Exception?.ToString(),
            properties.ToString());
    }
}
