using System.Collections.Concurrent;
using System.Data.Common;
using EduApi.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace XAUAT.EduApi.Tests.TestSupport;

/// <summary>
/// 临时 SQLite 文件上的 <see cref="EduContext"/> 工厂，表结构由真实迁移建立。
/// InMemory 提供程序不支持 ExecuteUpdate/ExecuteDelete，也不会执行迁移 SQL，这些行为只能在真实库上测。
/// </summary>
internal sealed class SqliteContextFactory : IDbContextFactory<EduContext>, IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("eduapi-tests-").FullName;

    /// <summary>随工厂一起删除的临时子目录路径。</summary>
    public string Folder(string name) => Path.Combine(_directory, name);

    /// <summary>设置后，下一次 SaveChanges 之前执行一次，用来制造并发写入。</summary>
    public Func<Task>? BeforeNextSave { get; set; }

    /// <summary>执行过的 SQL。生产数据库的每次往返都不便宜，用它守住接口的访问次数。</summary>
    public ConcurrentQueue<string> Commands { get; } = new();

    public static async Task<SqliteContextFactory> CreateAsync()
    {
        var factory = new SqliteContextFactory();
        await using var db = factory.CreateDbContext();
        await db.Database.MigrateAsync();
        return factory;
    }

    public EduContext CreateDbContext() => new(new DbContextOptionsBuilder<EduContext>()
        .UseSqlite($"Data Source={Folder("test.db")}")
        .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
        .AddInterceptors(new SaveHook(this), new CommandLog(this))
        .Options);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }

    private sealed class CommandLog(SqliteContextFactory owner) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            owner.Commands.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            owner.Commands.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class SaveHook(SqliteContextFactory owner) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var hook = owner.BeforeNextSave;
            owner.BeforeNextSave = null;
            if (hook != null) await hook();
            return result;
        }
    }
}
