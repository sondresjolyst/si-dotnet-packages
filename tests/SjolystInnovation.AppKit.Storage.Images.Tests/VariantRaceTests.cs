using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SjolystInnovation.AppKit.Tests;
using Xunit;

namespace SjolystInnovation.AppKit.Storage.Images.Tests;

/// <summary>Holds each insert of rendition rows until <paramref name="count"/> of them are waiting, so the saves run at the same time.</summary>
public sealed class InsertVariantsTogether(int count) : DbCommandInterceptor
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
        if (!command.CommandText.Contains("INSERT INTO \"ContentImageVariants\"", StringComparison.Ordinal))
            return;
        if (Interlocked.Increment(ref _waiting) == count)
            _all.TrySetResult();
        await _all.Task.WaitAsync(TimeSpan.FromSeconds(10));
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
        var together = new InsertVariantsTogether(2);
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
        var createIndex = await app.WithDbAsync(db => Task.FromResult(db.Database.GenerateCreateScript()
            .Split(';').Select(s => s.Trim()).Single(s => s.StartsWith("CREATE UNIQUE INDEX", StringComparison.Ordinal) && s.Contains("ContentImageVariants", StringComparison.Ordinal))));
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

        var migration = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL").RemoveDuplicateAppKitContentImageVariants();
        await app.WithDbAsync(async db =>
        {
            foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(migration.Operations, db.Model))
                await db.Database.ExecuteSqlRawAsync(command.CommandText);
            return await db.Database.ExecuteSqlRawAsync(createIndex);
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
}
