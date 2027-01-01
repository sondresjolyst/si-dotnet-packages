using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SjolystInnovation.AppKit.Tests;
using Xunit;

namespace SjolystInnovation.AppKit.Storage.Images.Tests;

/// <summary>
/// Holds each command that contains <paramref name="statement"/> until <paramref name="count"/> of them are
/// waiting, so the writes of two instances of the app run at the same time.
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

/// <summary>A unique violation that another constraint than the renditions' own raises.</summary>
public sealed class UniqueViolationException() : DbException("duplicate key value violates unique constraint")
{
    public override string SqlState => "23505";
}

/// <summary>Fails the next save of rendition rows once <see cref="Armed"/> is set.</summary>
public sealed class FailNextSave : SaveChangesInterceptor
{
    public bool Armed { get; set; }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (!Armed)
            return ValueTask.FromResult(result);
        Armed = false;
        throw new DbUpdateException("duplicate key value violates unique constraint", new UniqueViolationException());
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

/// <summary>Fails the second update of a rendition row, as a connection that drops after the first would.</summary>
public sealed class FailSecondRenditionUpdate : DbCommandInterceptor
{
    private int _updates;

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
        command.CommandText.Contains("UPDATE \"ContentImageVariants\"", StringComparison.Ordinal) && Interlocked.Increment(ref _updates) == 2
            ? throw new TimeoutException("The connection dropped.")
            : ValueTask.FromResult(result);
}

/// <summary>Two instances of the app that save the renditions of one image at the very same moment, on PostgreSQL.</summary>
public class RenditionRaceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static Task<List<ContentImageVariant>> EnsureAsync(TestApp app, TestDbContext db, string imageId, string storedPath, bool heal) =>
        ContentImageService<TestDbContext>.EnsureVariantsAsync(db, app.Processor, new VariantBackfill(time: app.Time), app.Store, imageId, storedPath, CancellationToken.None, heal);

    private static Task<string> StoredPathAsync(TestApp app, string imageId) =>
        app.WithDbAsync(db => db.Set<ContentImage>().Where(i => i.Id == imageId).Select(i => i.StoredPath).SingleAsync());

    private static Task<List<ContentImageVariant>> RowsAsync(TestApp app, string imageId) =>
        app.WithDbAsync(db => db.Set<ContentImageVariant>().AsNoTracking().Where(v => v.ContentImageId == imageId).ToListAsync());

    [Fact]
    public async Task Two_instances_saving_the_same_renditions_at_once_both_serve_the_stored_ones()
    {
        await using var pg = await PostgresDb.CreateAsync();
        await using var app = await TestApp.StartAsync(postgres: pg.ConnectionString);
        var imageId = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var storedPath = await StoredPathAsync(app, imageId);
        var together = new StatementsTogether("INSERT INTO \"ContentImageVariants\"", 2);
        await using var first = app.Open(together);
        await using var second = app.Open(together);

        var results = await Task.WhenAll(new[] { first, second }.Select(db => EnsureAsync(app, db, imageId, storedPath, heal: false))).WaitAsync(Timeout);

        var rows = await RowsAsync(app, imageId);
        Assert.Equal(4, rows.Count);
        foreach (var result in results)
            Assert.Equal(rows.Select(r => r.StoredPath).Order(), result.Select(r => r.StoredPath).Order());
        Assert.Equal(rows.Select(r => r.StoredPath).Append(storedPath).Order(), app.Files().Order());
    }

    [Fact]
    public async Task A_rendition_save_that_deadlocks_is_tried_again()
    {
        var deadlock = new DeadlockOnce();
        await using var app = await TestApp.StartAsync(interceptor: deadlock);
        var imageId = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var storedPath = await StoredPathAsync(app, imageId);
        deadlock.Armed = true;

        var result = await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(
            db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None));

        Assert.False(deadlock.Armed);
        Assert.Equal(4, result.Count);
        Assert.Equal((await RowsAsync(app, imageId)).Select(r => r.StoredPath).Order(), result.Select(r => r.StoredPath).Order());
    }

    [Fact]
    public async Task Two_instances_rewriting_the_same_lost_rendition_at_once_leave_no_file_without_a_row()
    {
        await using var pg = await PostgresDb.CreateAsync();
        await using var app = await TestApp.StartAsync(postgres: pg.ConnectionString);
        var imageId = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var storedPath = await StoredPathAsync(app, imageId);
        await app.WithDbAsync(db => EnsureAsync(app, db, imageId, storedPath, heal: false));
        var before = await RowsAsync(app, imageId);
        await app.Store.DeleteAsync(before[0].StoredPath);
        var together = new StatementsTogether("UPDATE \"ContentImageVariants\"", 2);
        await using var first = app.Open(together);
        await using var second = app.Open(together);

        var results = await Task.WhenAll(new[] { first, second }.Select(db => EnsureAsync(app, db, imageId, storedPath, heal: true))).WaitAsync(Timeout);

        var rows = await RowsAsync(app, imageId);
        Assert.Equal(before.Count, rows.Count);
        Assert.NotEqual(before[0].StoredPath, rows.Single(r => r.Id == before[0].Id).StoredPath);
        foreach (var result in results)
            Assert.Equal(rows.Select(r => r.StoredPath).Order(), result.Select(r => r.StoredPath).Order());
        Assert.Equal(rows.Select(r => r.StoredPath).Append(storedPath).Order(), app.Files().Order());
    }

    [Fact]
    public async Task A_failed_save_that_no_other_instance_caused_counts_as_a_failed_rewrite()
    {
        var fail = new FailNextSave();
        await using var app = await TestApp.StartAsync(interceptor: fail);
        var imageId = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var storedPath = await StoredPathAsync(app, imageId);
        await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None));
        var lost = (await RowsAsync(app, imageId))[0].StoredPath;
        await app.Store.DeleteAsync(lost);
        fail.Armed = true;

        var result = await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(
            db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None, heal: true));

        Assert.False(fail.Armed);
        Assert.Empty(result);
        Assert.True(app.Backfill.HealFailedRecently(imageId));
        Assert.Contains(lost, (await RowsAsync(app, imageId)).Select(r => r.StoredPath));
    }

    [Fact]
    public async Task A_heal_that_cannot_save_leaves_no_file_without_a_row_and_no_row_without_a_file()
    {
        var fail = new FailNextSave();
        await using var app = await TestApp.StartAsync(interceptor: fail);
        var imageId = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var storedPath = await StoredPathAsync(app, imageId);
        await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None));
        var lost = (await RowsAsync(app, imageId)).Select(r => r.StoredPath).ToList();
        foreach (var file in lost)
            await app.Store.DeleteAsync(file);
        await app.WithDbAsync(db => db.Set<ContentImageVariant>().Where(v => v.StoredPath == lost[0]).ExecuteDeleteAsync());
        fail.Armed = true;

        await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(
            db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None, heal: true));

        var rows = await RowsAsync(app, imageId);
        Assert.All(rows, r => Assert.True(lost.Contains(r.StoredPath) || File.Exists(Path.Combine(app.Root, r.StoredPath))));
        Assert.Equal(rows.Select(r => r.StoredPath).Where(p => !lost.Contains(p)).Append(storedPath).Order(), app.Files().Order());
    }

    [Fact]
    public async Task A_heal_that_fails_partway_keeps_the_files_its_saved_rows_point_at()
    {
        await using var app = await TestApp.StartAsync(interceptor: new FailSecondRenditionUpdate());
        var imageId = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var storedPath = await StoredPathAsync(app, imageId);
        await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None));
        var lost = (await RowsAsync(app, imageId)).Select(r => r.StoredPath).ToList();
        foreach (var file in lost)
            await app.Store.DeleteAsync(file);
        // A width without a row, as after a new width is added to the options, gets a new row in the same heal.
        await app.WithDbAsync(db => db.Set<ContentImageVariant>().Where(v => v.StoredPath == lost[0]).ExecuteDeleteAsync());

        await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(
            db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None, heal: true));

        var written = (await RowsAsync(app, imageId)).Select(r => r.StoredPath).Where(p => !lost.Contains(p)).ToList();
        Assert.Equal(2, written.Count);
        Assert.Equal(written.Append(storedPath).Order(), app.Files().Order());
    }

    [Fact]
    public async Task A_heal_on_a_provider_without_SQL_rewrites_the_lost_rendition()
    {
        await using var app = await TestApp.StartAsync();
        var imageId = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var storedPath = await StoredPathAsync(app, imageId);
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
        Assert.All(rows, r => Assert.True(File.Exists(Path.Combine(app.Root, r))));
    }
}
