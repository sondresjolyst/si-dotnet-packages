using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using SjolystInnovation.AppKit.Tests;
using Xunit;
using static SjolystInnovation.AppKit.AdminStats.Tests.TestDb;

namespace SjolystInnovation.AppKit.AdminStats.Tests;

public class PostgresWriterTests
{
    private const long LockKey = AppKitDailyStats<TestDbContext, DailyStatSnapshot>.LockKey;

    // A lock that is never released fails the test instead of stalling the run.
    private static CancellationTokenSource Bound()
    {
        var bound = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        bound.CancelAfter(TimeSpan.FromSeconds(30));
        return bound;
    }

    private static AppKitDailyStats<TestDbContext, DailyStatSnapshot> LiveOnly() =>
        new(Options.Create(new AppKitDailyStatsOptions<TestDbContext, DailyStatSnapshot> { LiveSampler = GargeSamplers.LiveAsync }), new FakeTimeProvider(Now));

    [Fact]
    public async Task Two_instances_that_store_the_same_day_write_one_row_and_log_no_error()
    {
        await using var database = await PostgresDb.CreateAsync();
        using var bound = Bound();
        using var logs = new FakeLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(logs));
        // Pooled like the apps, so a lock that outlives the write stays visible on an idle connection.
        var pooled = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Pooling = true }.ConnectionString;
        var polls = new LockPolls();
        TestDbContext NewContext() => new(new DbContextOptionsBuilder<TestDbContext>()
            .UseNpgsql(pooled)
            .UseLoggerFactory(loggerFactory)
            .AddInterceptors(polls)
            .Options);

        await using (var setup = NewContext())
        {
            await setup.Database.EnsureCreatedAsync();
            setup.AddRange(MakeUser("a", Today.AddDays(-5)), MakeUser("b", Today.AddDays(-1)), MakeUser("c", Today));
            setup.DailyStatSnapshots.Add(new DailyStatSnapshot { Date = Today.AddDays(-2), TotalUsers = 1 });
            await setup.SaveChangesAsync();
        }

        var time = new FakeTimeProvider(Now);
        var asOf = GargeSamplers.AsOf(time);
        var arrived = 0;
        var stats = new AppKitDailyStats<TestDbContext, DailyStatSnapshot>(Options.Create(new AppKitDailyStatsOptions<TestDbContext, DailyStatSnapshot>
        {
            LiveSampler = GargeSamplers.LiveAsync,
            AsOfSampler = async (context, day, ct) =>
            {
                // The first writer holds on until the second has read the table too, or has polled for the lock.
                if (Interlocked.Increment(ref arrived) == 1)
                    await WaitUntilAsync(() => Volatile.Read(ref arrived) > 1 || polls.Count > 1, ct);
                return await asOf(context, day, ct);
            },
        }), time);

        await using var first = NewContext();
        await using var second = NewContext();
        var results = await Task.WhenAll(
            Task.Run(() => stats.FreezeMissingDaysAsync(first, bound.Token)),
            Task.Run(() => stats.FreezeMissingDaysAsync(second, bound.Token)));

        Assert.Equal(1, results.Sum());
        await using var check = NewContext();
        var stored = await check.DailyStatSnapshots.AsNoTracking().OrderBy(s => s.Date).ToListAsync();
        Assert.Equal([Today.AddDays(-2), Today.AddDays(-1)], stored.Select(s => s.Date));
        Assert.Equal(2, stored[1].TotalUsers);
        Assert.DoesNotContain(logs.Collector.GetSnapshot(), r => r.Level >= LogLevel.Error);
        Assert.Equal(0L, await check.Database.SqlQuery<long>(
            $"SELECT count(*) AS \"Value\" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())").SingleAsync());
        NpgsqlConnection.ClearAllPools();
    }

    [Fact]
    public async Task A_writer_waits_for_the_lock_longer_than_the_command_timeout()
    {
        await using var database = await PostgresDb.CreateAsync();
        using var bound = Bound();
        var shortTimeout = new NpgsqlConnectionStringBuilder(database.ConnectionString) { CommandTimeout = 2 }.ConnectionString;
        TestDbContext NewContext() => new(new DbContextOptionsBuilder<TestDbContext>().UseNpgsql(shortTimeout).Options);
        await using (var setup = NewContext())
        {
            await setup.Database.EnsureCreatedAsync();
            setup.Users.Add(MakeUser("a", Today.AddDays(-5)));
            await setup.SaveChangesAsync();
        }

        await using var holder = new NpgsqlConnection(database.ConnectionString);
        await holder.OpenAsync();
        await using (var take = new NpgsqlCommand($"SELECT pg_advisory_lock({LockKey})", holder))
            await take.ExecuteScalarAsync();

        await using var writer = NewContext();
        var run = Task.Run(() => LiveOnly().FreezeMissingDaysAsync(writer, bound.Token));

        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.False(run.IsCompleted);
        await using (var release = new NpgsqlCommand($"SELECT pg_advisory_unlock({LockKey})", holder))
            await release.ExecuteScalarAsync();

        Assert.Equal(1, await run);
        await using var check = NewContext();
        Assert.Equal(Today.AddDays(-1), (await check.DailyStatSnapshots.SingleAsync()).Date);
    }

    [Fact]
    public async Task A_retried_attempt_leaves_no_rows_of_the_failed_attempt_behind()
    {
        await using var database = await PostgresDb.CreateAsync();
        using var bound = Bound();
        using var logs = new FakeLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(logs));
        var failOnce = new FailFirstSave();
        TestDbContext NewContext() => new(new DbContextOptionsBuilder<TestDbContext>()
            .UseNpgsql(database.ConnectionString, o => o.ExecutionStrategy(d => new RetryTransient(d)))
            .UseLoggerFactory(loggerFactory)
            .AddInterceptors(failOnce)
            .Options);
        await using (var setup = NewContext())
        {
            await setup.Database.EnsureCreatedAsync();
            setup.Users.Add(MakeUser("a", Today.AddDays(-5)));
            await setup.SaveChangesAsync();
        }
        failOnce.Armed = true;

        await using var writer = NewContext();
        Assert.Equal(1, await LiveOnly().FreezeMissingDaysAsync(writer, bound.Token));

        Assert.False(failOnce.Armed);
        Assert.Single(writer.ChangeTracker.Entries<DailyStatSnapshot>());
        await using var check = NewContext();
        Assert.Equal(Today.AddDays(-1), (await check.DailyStatSnapshots.SingleAsync()).Date);
        Assert.DoesNotContain(logs.Collector.GetSnapshot(), r => r.Level >= LogLevel.Error);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10))
                throw new TimeoutException("The second writer neither read the table nor polled for the lock.");
            await Task.Delay(20, ct);
        }
    }
}

/// <summary>Counts the polls for the snapshot lock across contexts.</summary>
public sealed class LockPolls : DbCommandInterceptor
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (command.CommandText.Contains("pg_try_advisory_xact_lock", StringComparison.Ordinal))
            Interlocked.Increment(ref _count);
        return ValueTask.FromResult(result);
    }
}

/// <summary>Fails the first save once armed, with an error that the execution strategy retries.</summary>
public sealed class FailFirstSave : SaveChangesInterceptor
{
    public bool Armed { get; set; }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (!Armed)
            return ValueTask.FromResult(result);
        Armed = false;
        throw new TransientTestException();
    }
}

public sealed class TransientTestException : Exception;

public sealed class RetryTransient(ExecutionStrategyDependencies dependencies) : ExecutionStrategy(dependencies, 3, TimeSpan.FromMilliseconds(10))
{
    protected override bool ShouldRetryOn(Exception exception) => exception is TransientTestException;
}
