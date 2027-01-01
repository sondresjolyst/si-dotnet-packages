using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using SjolystInnovation.AppKit.Tests;
using Xunit;

namespace SjolystInnovation.AppKit.Storage.Images.Tests;

/// <summary>Holds the cleanup right after the statement that locks the candidate images, until <see cref="Release"/> is set.</summary>
public sealed class PauseAfterLock : DbCommandInterceptor
{
    public TaskCompletionSource Locked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (command.CommandText.Contains("= ANY(", StringComparison.Ordinal))
        {
            Locked.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
        return result;
    }
}

/// <summary>Fails the next commit after the server has committed, as when the reply to the commit is lost.</summary>
public sealed class LoseCommitReply : DbTransactionInterceptor
{
    public bool Armed { get; set; }

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (!Armed)
            return Task.CompletedTask;
        Armed = false;
        throw new TimeoutException("The reply to the commit was lost.");
    }
}

/// <summary>The orphan cleanup against saves that reference the same image at the same time, on PostgreSQL.</summary>
public class PostgresOrphanCleanupTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static Task<ContentImage> CreateAsync(TestApp app) =>
        app.WithServiceAsync((images, _) => images.CreateAsync(new MemoryStream(TestImages.Png(800, 400)), "photo.png", "u1"));

    private static TestDbContext Open(PostgresDb pg) =>
        new(new DbContextOptionsBuilder<TestDbContext>().UseNpgsql(pg.ConnectionString).Options);

    /// <summary>Waits until a session in the test database waits for a row lock. Fails when <paramref name="waiter"/> ends first or time runs out.</summary>
    internal static async Task WaitForLockAsync(PostgresDb pg, Task waiter)
    {
        await using var connection = new NpgsqlConnection(pg.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock')", connection);
        var deadline = DateTime.UtcNow + Timeout;
        while (!(bool)(await command.ExecuteScalarAsync())!)
        {
            Assert.False(waiter.IsCompleted, "The operation finished without waiting for the lock.");
            Assert.True(DateTime.UtcNow < deadline, "No session waited for the lock in time.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task DeleteOrphans_keeps_an_image_that_gains_a_reference_while_the_cleanup_runs()
    {
        await using var pg = await PostgresDb.CreateAsync();
        await using var app = await TestApp.StartAsync(postgres: pg.ConnectionString);
        var image = await CreateAsync(app);
        await using var other = Open(pg);
        await using var transaction = await other.Database.BeginTransactionAsync();
        other.RecipeSteps.Add(new RecipeStep { ContentImageId = image.Id });
        await other.SaveChangesAsync();

        var cleanup = app.WithServiceAsync((images, _) => images.DeleteOrphansAsync([image.Id]));
        await WaitForLockAsync(pg, cleanup);
        await transaction.CommitAsync();

        Assert.Equal(0, await cleanup.WaitAsync(Timeout));
        Assert.Equal(1, await app.WithDbAsync(db => db.Set<ContentImage>().CountAsync()));
        Assert.Equal(5, app.Files().Length);
        Assert.Equal(image.Id, await app.WithDbAsync(db => db.RecipeSteps.Select(s => s.ContentImageId).SingleAsync()));
    }

    [Fact]
    public async Task A_reference_saved_after_the_cleanup_locked_the_image_fails_on_its_foreign_key()
    {
        await using var pg = await PostgresDb.CreateAsync();
        var pause = new PauseAfterLock();
        await using var app = await TestApp.StartAsync(postgres: pg.ConnectionString, interceptor: pause);
        var image = await CreateAsync(app);

        var cleanup = app.WithServiceAsync((images, _) => images.DeleteOrphansAsync([image.Id]));
        await pause.Locked.Task.WaitAsync(Timeout);
        await using var other = Open(pg);
        other.RecipeSteps.Add(new RecipeStep { ContentImageId = image.Id });
        var save = other.SaveChangesAsync();
        await WaitForLockAsync(pg, save);
        pause.Release.TrySetResult();

        Assert.Equal(1, await cleanup.WaitAsync(Timeout));
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => save.WaitAsync(Timeout));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        Assert.Equal(0, await app.WithDbAsync(db => db.RecipeSteps.CountAsync()));
        Assert.Equal(0, await app.WithDbAsync(db => db.Set<ContentImage>().CountAsync()));
        Assert.Empty(app.Files());
    }

    [Fact]
    public async Task A_cleanup_that_PostgreSQL_ends_in_a_deadlock_tries_again_and_keeps_both_images()
    {
        await using var pg = await PostgresDb.CreateAsync();
        // The cleanup checks for a deadlock first and so is the session PostgreSQL ends. The other save
        // waits much longer before it checks.
        await using (var setup = new NpgsqlConnection(pg.ConnectionString))
        {
            await setup.OpenAsync();
            var name = new NpgsqlConnectionStringBuilder(pg.ConnectionString).Database;
            await using var command = new NpgsqlCommand($"ALTER DATABASE \"{name}\" SET deadlock_timeout = '2s'", setup);
            await command.ExecuteNonQueryAsync();
        }
        await using var app = await TestApp.StartAsync(postgres: pg.ConnectionString);
        await CreateAsync(app);
        await CreateAsync(app);
        // The cleanup locks the rows in key order, so it holds the first and waits for the second.
        var ids = await app.WithDbAsync(db => db.Database.SqlQueryRaw<string>("SELECT \"Id\" AS \"Value\" FROM \"ContentImages\" ORDER BY \"Id\"").ToListAsync());
        var (first, second) = (ids[0], ids[1]);
        await using var other = Open(pg);
        await using var transaction = await other.Database.BeginTransactionAsync();
        await other.Database.ExecuteSqlRawAsync("SET deadlock_timeout = '1min'");
        other.RecipeSteps.Add(new RecipeStep { ContentImageId = second });
        await other.SaveChangesAsync();

        var cleanup = app.WithServiceAsync((images, _) => images.DeleteOrphansAsync([first, second]));
        await WaitForLockAsync(pg, cleanup);
        other.RecipeSteps.Add(new RecipeStep { ContentImageId = first });
        await other.SaveChangesAsync().WaitAsync(Timeout);
        await transaction.CommitAsync();

        Assert.Equal(0, await cleanup.WaitAsync(Timeout));
        Assert.Equal(2, await app.WithDbAsync(db => db.Set<ContentImage>().CountAsync()));
        Assert.Equal(10, app.Files().Length);
        var referenced = await app.WithDbAsync(db => db.RecipeSteps.Select(s => s.ContentImageId!).ToListAsync());
        Assert.Equal(ids, referenced.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_retry_after_a_lost_commit_reply_still_deletes_the_files()
    {
        await using var pg = await PostgresDb.CreateAsync();
        var lose = new LoseCommitReply();
        await using var app = await TestApp.StartAsync(postgres: pg.ConnectionString, interceptor: lose, retryOnFailure: true);
        var image = await CreateAsync(app);
        lose.Armed = true;

        await app.WithServiceAsync((images, _) => images.DeleteOrphansAsync([image.Id]));

        Assert.False(lose.Armed);
        Assert.Equal(0, await app.WithDbAsync(db => db.Set<ContentImage>().CountAsync()));
        Assert.Empty(app.Files());
    }
}
