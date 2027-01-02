using Microsoft.EntityFrameworkCore;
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
    [Fact]
    public async Task Two_instances_that_store_the_same_day_write_one_row_and_log_no_error()
    {
        await using var database = await PostgresDb.CreateAsync();
        using var logs = new FakeLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(logs));
        // Pooled like the apps, so a lock that outlives the write stays visible on an idle connection.
        var pooled = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Pooling = true }.ConnectionString;
        TestDbContext NewContext() => new(new DbContextOptionsBuilder<TestDbContext>()
            .UseNpgsql(pooled)
            .UseLoggerFactory(loggerFactory)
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
                // The first writer holds on until the second has read the table too, or waits for the lock.
                if (Interlocked.Increment(ref arrived) == 1)
                    await WaitForRivalAsync(database, () => Volatile.Read(ref arrived) > 1, ct);
                return await asOf(context, day, ct);
            },
        }), time);

        await using var first = NewContext();
        await using var second = NewContext();
        var results = await Task.WhenAll(
            Task.Run(() => stats.FreezeMissingDaysAsync(first)),
            Task.Run(() => stats.FreezeMissingDaysAsync(second)));

        Assert.Equal(1, results.Sum());
        await using var check = NewContext();
        var stored = await check.DailyStatSnapshots.AsNoTracking().OrderBy(s => s.Date).ToListAsync();
        Assert.Equal([Today.AddDays(-2), Today.AddDays(-1)], stored.Select(s => s.Date));
        Assert.Equal(2, stored[1].TotalUsers);
        Assert.DoesNotContain(logs.Collector.GetSnapshot(), r => r.Level >= LogLevel.Error);
        Assert.Equal(0L, await check.Database.SqlQuery<long>($"SELECT count(*) AS \"Value\" FROM pg_locks WHERE locktype = 'advisory'").SingleAsync());
        NpgsqlConnection.ClearAllPools();
    }

    private static async Task WaitForRivalAsync(PostgresDb database, Func<bool> rivalRead, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(ct);
        await using var waiting = new NpgsqlCommand(
            "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())",
            connection);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!rivalRead() && (long)(await waiting.ExecuteScalarAsync(ct))! == 0)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The second writer neither read the table nor waited for the lock.");
            await Task.Delay(20, ct);
        }
    }
}
