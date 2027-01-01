using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using SjolystInnovation.AppKit.Tests;
using Xunit;

namespace SjolystInnovation.AppKit.Storage.Images.Tests;

/// <summary>
/// Holds each command that contains <paramref name="statement"/> until <paramref name="count"/> of them are
/// waiting, so the writes of two replicas run at the same time.
/// </summary>
public sealed class StatementsTogether(string statement, int count) : DbCommandInterceptor
{
    private int _waiting;
    private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await WaitAsync(command);
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await WaitAsync(command);
        return result;
    }

    private async Task WaitAsync(DbCommand command)
    {
        if (!command.CommandText.Contains(statement, StringComparison.Ordinal))
            return;
        if (Interlocked.Increment(ref _waiting) == count)
            _all.TrySetResult();
        await _all.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
}

/// <summary>Fails the next save once <see cref="Armed"/> is set, as PostgreSQL does to break a deadlock.</summary>
public sealed class DeadlockOnce : SaveChangesInterceptor
{
    public bool Armed { get; set; }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (!Armed)
            return ValueTask.FromResult(result);
        Armed = false;
        throw new DbUpdateException("deadlock detected", new DeadlockException());
    }
}

/// <summary>A unique violation that another constraint than the renditions' own raises.</summary>
public sealed class UniqueViolationException() : DbException("duplicate key value violates unique constraint")
{
    public override string SqlState => "23505";
}

/// <summary>Fails the next update of a rendition row once <see cref="Armed"/> is set.</summary>
public sealed class FailRenditionUpdate : DbCommandInterceptor
{
    internal const string Update = "UPDATE \"ContentImageVariants\"";

    public bool Armed { get; set; }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (!Armed || !command.CommandText.Contains(Update, StringComparison.Ordinal))
            return ValueTask.FromResult(result);
        Armed = false;
        throw new UniqueViolationException();
    }
}

/// <summary>Fails the second update of a rendition row, as a connection that drops after the first would.</summary>
public sealed class FailSecondRenditionUpdate : DbCommandInterceptor
{
    private int _updates;

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
        command.CommandText.Contains(FailRenditionUpdate.Update, StringComparison.Ordinal) && Interlocked.Increment(ref _updates) == 2
            ? throw new TimeoutException("The connection dropped.")
            : ValueTask.FromResult(result);
}

/// <summary>Renditions that two app replicas write for the same image.</summary>
public class VariantRaceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Two_replicas_writing_the_same_renditions_leave_one_row_per_width()
    {
        await using var pg = await PostgresDb.CreateAsync();
        await using var app = await TestApp.StartAsync(postgres: pg.ConnectionString);
        var imageId = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var storedPath = await app.WithDbAsync(db => db.Set<ContentImage>().Where(i => i.Id == imageId).Select(i => i.StoredPath).SingleAsync());
        var together = new StatementsTogether("INSERT INTO \"ContentImageVariants\"", 2);
        var options = new DbContextOptionsBuilder<TestDbContext>().UseNpgsql(pg.ConnectionString).AddInterceptors(together).Options;
        await using var first = new TestDbContext(options);
        await using var second = new TestDbContext(options);

        // Each replica has its own lock per image, so neither waits for the other.
        var writes = new[] { first, second }.Select(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(
            db, app.Processor, new VariantBackfill(), app.Store, imageId, storedPath, CancellationToken.None)).ToList();
        var results = await Task.WhenAll(writes).WaitAsync(Timeout);

        var rows = await app.WithDbAsync(db => db.Set<ContentImageVariant>().Where(v => v.ContentImageId == imageId).ToListAsync());
        Assert.NotEmpty(rows);
        Assert.Equal(rows.Count, rows.Select(r => r.Width).Distinct().Count());
        foreach (var result in results)
            Assert.Equal(rows.Select(r => r.StoredPath).Order(), result.Select(r => r.StoredPath).Order());
        Assert.Equal(rows.Select(r => r.StoredPath).Append(storedPath).Order(), app.Files().Order());
    }

    [Fact]
    public async Task Removing_duplicate_renditions_keeps_the_row_with_the_lowest_id_per_width()
    {
        await using var pg = await PostgresDb.CreateAsync();
        await using var app = await TestApp.StartAsync(postgres: pg.ConnectionString);
        var first = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var second = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var createIndex = await CreateIndexSqlAsync(app);
        var dropIndex = "DROP INDEX \"" + createIndex.Split('"')[1] + "\"";
        await app.WithDbAsync(db => db.Database.ExecuteSqlRawAsync(dropIndex));

        (string ImageId, string Id, int Width)[] seeded =
        [
            (first, "c0000000000000000000000000000000", 384),
            (first, "a0000000000000000000000000000000", 384),
            (first, "b0000000000000000000000000000000", 384),
            (first, "d0000000000000000000000000000000", 640),
            (first, "90000000000000000000000000000000", 640),
            (first, "e0000000000000000000000000000000", 768),
            (second, "f0000000000000000000000000000000", 384),
        ];
        await app.WithDbAsync(db =>
        {
            db.Set<ContentImageVariant>().AddRange(seeded.Select(s => new ContentImageVariant { Id = s.Id, ContentImageId = s.ImageId, Width = s.Width, StoredPath = $"{s.Id}.webp" }));
            return db.SaveChangesAsync();
        });

        await app.WithDbAsync(async db =>
        {
            await using var migration = await db.Database.BeginTransactionAsync();
            await RemoveDuplicatesAsync(db);
            await db.Database.ExecuteSqlRawAsync(createIndex);
            await migration.CommitAsync();
            return 0;
        });

        var kept = await app.WithDbAsync(db => db.Set<ContentImageVariant>().OrderBy(v => v.Id).Select(v => v.Id).ToListAsync());
        Assert.Equal(
            ["90000000000000000000000000000000", "a0000000000000000000000000000000", "e0000000000000000000000000000000", "f0000000000000000000000000000000"],
            kept);
    }

    [Fact]
    public async Task A_rendition_save_that_deadlocks_is_tried_again()
    {
        var deadlock = new DeadlockOnce();
        await using var app = await TestApp.StartAsync(interceptor: deadlock);
        var imageId = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var storedPath = await app.WithDbAsync(db => db.Set<ContentImage>().Where(i => i.Id == imageId).Select(i => i.StoredPath).SingleAsync());
        deadlock.Armed = true;

        var result = await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(
            db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None));

        Assert.False(deadlock.Armed);
        Assert.NotEmpty(result);
        var rows = await app.WithDbAsync(db => db.Set<ContentImageVariant>().Where(v => v.ContentImageId == imageId).Select(v => v.StoredPath).ToListAsync());
        Assert.Equal(result.Select(r => r.StoredPath).Order(), rows.Order());
    }

    private static async Task RemoveDuplicatesAsync(TestDbContext db)
    {
        var migration = new MigrationBuilder(db.Database.ProviderName).RemoveDuplicateAppKitContentImageVariants();
        foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(migration.Operations, db.Model))
            await db.Database.ExecuteSqlRawAsync(command.CommandText);
    }

    private static Task<string> CreateIndexSqlAsync(TestApp app) =>
        app.WithDbAsync(db => Task.FromResult(db.Database.GenerateCreateScript()
            .Split(';').Select(s => s.Trim()).Single(s => s.StartsWith("CREATE UNIQUE INDEX", StringComparison.Ordinal) && s.Contains("ContentImageVariants", StringComparison.Ordinal))));

    /// <summary>Waits until a session in the test database waits for a lock. Fails when <paramref name="waiter"/> ends first.</summary>
    private static async Task WaitForLockAsync(PostgresDb pg, Task waiter)
    {
        await using var connection = new NpgsqlConnection(pg.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock')", connection);
        var deadline = DateTime.UtcNow + Timeout;
        while (!(bool)(await command.ExecuteScalarAsync())!)
        {
            Assert.False(waiter.IsCompleted, "The save finished without waiting for the lock.");
            Assert.True(DateTime.UtcNow < deadline, "No session waited for the lock in time.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task A_replica_that_saves_a_duplicate_while_the_migration_runs_waits_and_then_fails()
    {
        await using var pg = await PostgresDb.CreateAsync();
        await using var app = await TestApp.StartAsync(postgres: pg.ConnectionString);
        var imageId = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var createIndex = await CreateIndexSqlAsync(app);
        var dropIndex = "DROP INDEX \"" + createIndex.Split('"')[1] + "\"";
        await app.WithDbAsync(db => db.Database.ExecuteSqlRawAsync(dropIndex));
        await app.WithDbAsync(db =>
        {
            db.Add(new ContentImageVariant { ContentImageId = imageId, Width = 384, StoredPath = "kept.webp" });
            return db.SaveChangesAsync();
        });
        var options = new DbContextOptionsBuilder<TestDbContext>().UseNpgsql(pg.ConnectionString).Options;
        await using var migrating = new TestDbContext(options);
        await using var replica = new TestDbContext(options);

        await using var migration = await migrating.Database.BeginTransactionAsync();
        await RemoveDuplicatesAsync(migrating);
        replica.Add(new ContentImageVariant { ContentImageId = imageId, Width = 384, StoredPath = "duplicate.webp" });
        var save = replica.SaveChangesAsync();
        await WaitForLockAsync(pg, save);
        await migrating.Database.ExecuteSqlRawAsync(createIndex);
        await migration.CommitAsync();

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => save.WaitAsync(Timeout));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        Assert.Equal(["kept.webp"], await app.WithDbAsync(db => db.Set<ContentImageVariant>().Select(v => v.StoredPath).ToListAsync()));
    }

    [Fact]
    public async Task Two_replicas_rewriting_the_same_lost_rendition_leave_no_file_without_a_row()
    {
        await using var pg = await PostgresDb.CreateAsync();
        await using var app = await TestApp.StartAsync(postgres: pg.ConnectionString);
        var imageId = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var storedPath = await app.WithDbAsync(db => db.Set<ContentImage>().Where(i => i.Id == imageId).Select(i => i.StoredPath).SingleAsync());
        await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None));
        var before = await app.WithDbAsync(db => db.Set<ContentImageVariant>().Where(v => v.ContentImageId == imageId).ToListAsync());
        await app.Store.DeleteAsync(before[0].StoredPath);
        var together = new StatementsTogether(FailRenditionUpdate.Update, 2);
        var options = new DbContextOptionsBuilder<TestDbContext>().UseNpgsql(pg.ConnectionString).AddInterceptors(together).Options;
        await using var first = new TestDbContext(options);
        await using var second = new TestDbContext(options);

        var results = await Task.WhenAll(new[] { first, second }.Select(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(
            db, app.Processor, new VariantBackfill(), app.Store, imageId, storedPath, CancellationToken.None, heal: true))).WaitAsync(Timeout);

        var rows = await app.WithDbAsync(db => db.Set<ContentImageVariant>().Where(v => v.ContentImageId == imageId).ToListAsync());
        Assert.Equal(before.Count, rows.Count);
        Assert.NotEqual(before[0].StoredPath, rows.Single(r => r.Id == before[0].Id).StoredPath);
        foreach (var result in results)
            Assert.Equal(rows.Select(r => r.StoredPath).Order(), result.Select(r => r.StoredPath).Order());
        Assert.Equal(rows.Select(r => r.StoredPath).Append(storedPath).Order(), app.Files().Order());
    }

    [Fact]
    public async Task A_heal_that_fails_partway_keeps_the_files_its_saved_rows_point_at()
    {
        var fail = new FailSecondRenditionUpdate();
        await using var app = await TestApp.StartAsync(interceptor: fail);
        var imageId = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var storedPath = await app.WithDbAsync(db => db.Set<ContentImage>().Where(i => i.Id == imageId).Select(i => i.StoredPath).SingleAsync());
        await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None));
        var lost = await app.WithDbAsync(db => db.Set<ContentImageVariant>().Select(v => v.StoredPath).ToListAsync());
        foreach (var file in lost)
            await app.Store.DeleteAsync(file);
        // A width without a row, as after a new width is added to the options, gets a new row in the same heal.
        await app.WithDbAsync(db => db.Set<ContentImageVariant>().Where(v => v.StoredPath == lost[0]).ExecuteDeleteAsync());

        await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(
            db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None, heal: true));

        var written = await app.WithDbAsync(db => db.Set<ContentImageVariant>().Where(v => !lost.Contains(v.StoredPath)).Select(v => v.StoredPath).ToListAsync());
        Assert.Equal(2, written.Count);
        Assert.Equal(written.Append(storedPath).Order(), app.Files().Order());
    }

    [Fact]
    public async Task A_heal_on_a_provider_without_SQL_rewrites_the_lost_rendition()
    {
        await using var app = await TestApp.StartAsync();
        var imageId = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var storedPath = await app.WithDbAsync(db => db.Set<ContentImage>().Where(i => i.Id == imageId).Select(i => i.StoredPath).SingleAsync());
        var options = new DbContextOptionsBuilder<TestDbContext>().UseInMemoryDatabase($"images-{Guid.NewGuid():N}").Options;
        await using (var seed = new TestDbContext(options))
        {
            seed.Add(new ContentImage { Id = imageId, FileName = "old.png", ContentType = "image/png", StoredPath = storedPath });
            await seed.SaveChangesAsync();
            await ContentImageService<TestDbContext>.EnsureVariantsAsync(seed, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None);
        }
        await using var db = new TestDbContext(options);
        var lost = await db.Set<ContentImageVariant>().AsNoTracking().Select(v => v.StoredPath).FirstAsync();
        await app.Store.DeleteAsync(lost);

        var result = await ContentImageService<TestDbContext>.EnsureVariantsAsync(db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None, heal: true);

        Assert.False(app.Backfill.HealFailedRecently(imageId));
        await using var check = new TestDbContext(options);
        var rows = await check.Set<ContentImageVariant>().Select(v => v.StoredPath).ToListAsync();
        Assert.DoesNotContain(lost, rows);
        Assert.Equal(rows.Order(), result.Select(r => r.StoredPath).Order());
        foreach (var path in rows)
            Assert.True(await app.Store.ExistsAsync(path));
    }

    [Fact]
    public async Task A_unique_violation_that_no_other_replica_caused_counts_as_a_failed_rewrite()
    {
        var fail = new FailRenditionUpdate();
        await using var app = await TestApp.StartAsync(interceptor: fail);
        var imageId = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var storedPath = await app.WithDbAsync(db => db.Set<ContentImage>().Where(i => i.Id == imageId).Select(i => i.StoredPath).SingleAsync());
        await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None));
        var lost = await app.WithDbAsync(db => db.Set<ContentImageVariant>().Select(v => v.StoredPath).FirstAsync());
        await app.Store.DeleteAsync(lost);
        fail.Armed = true;

        var result = await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(
            db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None, heal: true));

        Assert.False(fail.Armed);
        Assert.Empty(result);
        Assert.True(app.Backfill.HealFailedRecently(imageId));
        Assert.Contains(lost, await app.WithDbAsync(db => db.Set<ContentImageVariant>().Select(v => v.StoredPath).ToListAsync()));
    }
}
