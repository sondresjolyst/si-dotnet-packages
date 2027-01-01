using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SjolystInnovation.AppKit.Tests;
using Xunit;

namespace SjolystInnovation.AppKit.Hosting.Tests;

public sealed class IndexDbContext(DbContextOptions<IndexDbContext> options) : DbContext(options);

[DbContext(typeof(IndexDbContext))]
[Migration("20260101000000_CreateItems")]
public sealed class CreateItems : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""CREATE TABLE "Items" ("Id" integer PRIMARY KEY, "Name" text)""");
}

[DbContext(typeof(IndexDbContext))]
[Migration("20260102000000_IndexItemNames")]
public sealed class IndexItemNames : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""CREATE INDEX CONCURRENTLY "IX_Items_Name" ON "Items" ("Name")""", suppressTransaction: true);
}

public sealed class MigrationLockWaitTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static ServiceProvider Instance(string connectionString, string name, IInterceptor? interceptor = null) =>
        new ServiceCollection()
            .AddLogging()
            .AddDbContext<IndexDbContext>(o =>
            {
                o.UseNpgsql(new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = name }.ConnectionString)
                    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
                if (interceptor is not null)
                    o.AddInterceptors(interceptor);
            })
            .BuildServiceProvider();

    [Fact]
    public async Task A_concurrent_index_build_finishes_while_another_instance_waits_for_the_migration_lock()
    {
        await using var database = await PostgresDb.CreateAsync();
        var configuration = new ConfigurationBuilder().Build();
        var gate = new IndexBuildGate();
        await using var a = Instance(database.ConnectionString, "appkit-a", gate);
        await using var b = Instance(database.ConnectionString, "appkit-b");
        using var cancel = new CancellationTokenSource();

        var runA = a.MigrateAppKitDatabaseAsync<IndexDbContext>(configuration, cancellationToken: cancel.Token);
        await gate.Reached.WaitAsync(Bound);
        var runB = b.MigrateAppKitDatabaseAsync<IndexDbContext>(configuration, cancellationToken: cancel.Token);
        await WaitForLockWaiterAsync(database.ConnectionString, "appkit-b", runB);
        gate.Open();

        var both = Task.WhenAll(runA, runB);
        try
        {
            await both.WaitAsync(Bound);
        }
        catch (TimeoutException)
        {
            await cancel.CancelAsync();
            await both.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            Assert.Fail($"The instances did not finish within {Bound}.");
        }

        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """SELECT (SELECT count(*) FROM "__EFMigrationsHistory") || '/' || (SELECT count(*) FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid WHERE c.relname = 'IX_Items_Name' AND i.indisvalid)""",
            connection);
        Assert.Equal("2/1", await command.ExecuteScalarAsync());
    }

    private static async Task WaitForLockWaiterAsync(string connectionString, string applicationName, Task run)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE application_name = @name AND query LIKE @query", connection);
        command.Parameters.AddWithValue("name", applicationName);
        command.Parameters.AddWithValue("query", $"%advisory_lock({DatabaseMigrationExtensions.MigrationLock.Key})%");
        var deadline = DateTime.UtcNow + Bound;
        while ((long)(await command.ExecuteScalarAsync())! == 0)
        {
            Assert.False(run.IsCompleted, "The second instance finished before it waited for the migration lock.");
            Assert.True(DateTime.UtcNow < deadline, "The second instance never waited for the migration lock.");
            await Task.Delay(20);
        }
    }

    // Holds the index build until the test has seen the other instance wait for the lock.
    private sealed class IndexBuildGate : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public void Open() => _open.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("CONCURRENTLY", StringComparison.Ordinal))
            {
                _reached.TrySetResult();
                await _open.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
}
