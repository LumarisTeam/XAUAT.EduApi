using Serilog.Events;

namespace XAUAT.EduApi.Logging;

public interface ILogStore
{
    void Add(IReadOnlyCollection<LogEntry> entries);

    IReadOnlyList<LogEntry> Query(
        int page,
        int pageSize,
        LogEventLevel? minimumLevel = null,
        string? search = null);

    int Count(LogEventLevel? minimumLevel = null, string? search = null);
}
