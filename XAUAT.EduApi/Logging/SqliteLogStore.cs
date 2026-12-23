using Microsoft.Data.Sqlite;
using Serilog.Events;

namespace XAUAT.EduApi.Logging;

/// <summary>
/// 日志的本地 SQLite 存储，与业务库（<c>EduContext</c>）完全独立。
/// <para>
/// 刻意用裸 ADO.NET 而不是 EF Core：EF 自己会写日志，用它存日志会形成
/// “写日志 → 产生日志 → 再写日志”的循环。
/// </para>
/// </summary>
public sealed class SqliteLogStore(
    string databasePath,
    TimeSpan? retention = null,
    int maxEntries = 500_000) : ILogStore
{
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(1);

    private readonly string _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();
    private readonly TimeSpan _retention = retention ?? TimeSpan.FromDays(31);
    private readonly Lock _initializeLock = new();
    private volatile bool _initialized;
    private DateTimeOffset _lastCleanup = DateTimeOffset.MinValue;

    public void Add(IReadOnlyCollection<LogEntry> entries)
    {
        if (entries.Count == 0) return;

        using var connection = Open();
        using (var transaction = connection.BeginTransaction())
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO Logs (Timestamp, Level, Message, Source, Exception, Properties)
                VALUES ($timestamp, $level, $message, $source, $exception, $properties)
                """;
            var timestamp = command.Parameters.Add("$timestamp", SqliteType.Integer);
            var level = command.Parameters.Add("$level", SqliteType.Integer);
            var message = command.Parameters.Add("$message", SqliteType.Text);
            var source = command.Parameters.Add("$source", SqliteType.Text);
            var exception = command.Parameters.Add("$exception", SqliteType.Text);
            var properties = command.Parameters.Add("$properties", SqliteType.Text);

            foreach (var entry in entries)
            {
                timestamp.Value = entry.Timestamp.UtcTicks;
                level.Value = (int)Enum.Parse<LogEventLevel>(entry.Level, true);
                message.Value = entry.Message;
                source.Value = (object?)entry.Source ?? DBNull.Value;
                exception.Value = (object?)entry.Exception ?? DBNull.Value;
                properties.Value = (object?)entry.Properties ?? DBNull.Value;
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }

        var now = DateTimeOffset.UtcNow;
        if (now - _lastCleanup < CleanupInterval) return;
        _lastCleanup = now;
        Cleanup(connection, now);
    }

    public IReadOnlyList<LogEntry> Query(int page, int pageSize, LogEventLevel? minimumLevel = null, string? search = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            $"""
             SELECT Timestamp, Level, Message, Source, Exception, Properties
             FROM Logs{BuildFilter(command, minimumLevel, search)}
             ORDER BY Timestamp DESC, Id DESC
             LIMIT $limit OFFSET $offset
             """;
        command.Parameters.AddWithValue("$limit", pageSize);
        command.Parameters.AddWithValue("$offset", (page - 1L) * pageSize);

        var entries = new List<LogEntry>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            entries.Add(new LogEntry(
                new DateTimeOffset(reader.GetInt64(0), TimeSpan.Zero).ToLocalTime(),
                ((LogEventLevel)reader.GetInt32(1)).ToString(),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        return entries;
    }

    public int Count(LogEventLevel? minimumLevel = null, string? search = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM Logs{BuildFilter(command, minimumLevel, search)}";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static string BuildFilter(SqliteCommand command, LogEventLevel? minimumLevel, string? search)
    {
        var conditions = new List<string>();
        if (minimumLevel is not null)
        {
            conditions.Add("Level >= $minimumLevel");
            command.Parameters.AddWithValue("$minimumLevel", (int)minimumLevel.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            conditions.Add(
                @"(Message LIKE $search ESCAPE '\' OR Source LIKE $search ESCAPE '\' OR Exception LIKE $search ESCAPE '\')");
            // 关键词按字面匹配：% 和 _ 是 LIKE 通配符，必须转义。
            var escaped = search.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
            command.Parameters.AddWithValue("$search", $"%{escaped}%");
        }

        return conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions);
    }

    /// <summary>
    /// 按天数清理，再按条数兜底，避免异常风暴写满磁盘。
    /// 删除后文件不会变小，但空出的页会被后续写入复用。
    /// </summary>
    private void Cleanup(SqliteConnection connection, DateTimeOffset now)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            DELETE FROM Logs WHERE Timestamp < $cutoff;
            DELETE FROM Logs WHERE Id <= (SELECT MAX(Id) FROM Logs) - $maxEntries;
            """;
        command.Parameters.AddWithValue("$cutoff", (now - _retention).UtcTicks);
        command.Parameters.AddWithValue("$maxEntries", maxEntries);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// 首次使用时才建库，而不是在构造函数里：目录不可写时只损失日志落库，不会让服务起不来。
    /// </summary>
    private SqliteConnection Open()
    {
        if (!_initialized)
        {
            lock (_initializeLock)
            {
                if (!_initialized)
                {
                    Initialize();
                    _initialized = true;
                }
            }
        }

        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            // synchronous 是连接级设置。WAL + NORMAL 在进程崩溃时不丢已提交数据，且不必每批都 fsync。
            Execute(connection, "PRAGMA synchronous = NORMAL;");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);

        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        // WAL 让 /Logs 查询与后台写入互不阻塞。
        Execute(connection,
            """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS Logs (
                Id         INTEGER PRIMARY KEY AUTOINCREMENT,
                Timestamp  INTEGER NOT NULL, -- UTC ticks
                Level      INTEGER NOT NULL, -- Serilog LogEventLevel：0 Verbose … 5 Fatal
                Message    TEXT    NOT NULL,
                Source     TEXT,
                Exception  TEXT,
                Properties TEXT
            );
            CREATE INDEX IF NOT EXISTS IX_Logs_Timestamp ON Logs (Timestamp);
            CREATE INDEX IF NOT EXISTS IX_Logs_Level ON Logs (Level);
            """);
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
