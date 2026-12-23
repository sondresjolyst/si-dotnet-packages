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

/// <summary>The orphan cleanup against saves that reference the same image at the same time, on PostgreSQL.</summary>
public class PostgresOrphanCleanupTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static Task<ContentImage> CreateAsync(TestApp app) =>
        app.WithServiceAsync((images, _) => images.CreateAsync(new MemoryStream(TestImages.Png(800, 400)), "photo.png", "u1"));

    private static TestDbContext Open(PostgresDb pg) =>
        new(new DbContextOptionsBuilder<TestDbContext>().UseNpgsql(pg.ConnectionString).Options);

    /// <summary>Waits until a session in the test database waits for a row lock. Fails when <paramref name="waiter"/> ends first or time runs out.</summary>
    private static async Task WaitForLockAsync(PostgresDb pg, Task waiter)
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
}
