using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using SjolystInnovation.AppKit.Tests;
using Xunit;

namespace SjolystInnovation.AppKit.Storage.Images.Tests;

/// <summary>Runs <paramref name="before"/> once, right before the context's first save.</summary>
public sealed class BeforeFirstSave(Func<Task> before) : SaveChangesInterceptor
{
    private bool _ran;

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (!_ran)
        {
            _ran = true;
            await before();
        }
        return result;
    }
}

/// <summary>Holds the first insert of renditions until <see cref="Release"/> is set, and gives the widths in the order it inserts them.</summary>
public sealed class HoldRenditionInsert : DbCommandInterceptor
{
    private int _held;

    public TaskCompletionSource<List<int>> Inserting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await HoldAsync(command);
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await HoldAsync(command);
        return result;
    }

    private async Task HoldAsync(DbCommand command)
    {
        if (!command.CommandText.Contains("INSERT INTO \"ContentImageVariants\"", StringComparison.Ordinal) || Interlocked.Exchange(ref _held, 1) == 1)
            return;
        Inserting.TrySetResult(command.Parameters.Cast<DbParameter>().Select(p => p.Value).OfType<int>().ToList());
        await Release.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
}

/// <summary>Fails every update of a rendition row while <see cref="Fail"/> is set, as a connection that drops after the save would.</summary>
public sealed class FailRenditionUpdates : DbCommandInterceptor
{
    public bool Fail { get; set; }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
        Fail && command.CommandText.StartsWith("UPDATE \"ContentImageVariants\"", StringComparison.Ordinal)
            ? throw new InvalidOperationException("The connection dropped.")
            : ValueTask.FromResult(result);
}

/// <summary>Two instances of the app that write the renditions of one image at the same time, on SQLite and PostgreSQL.</summary>
public class ConcurrentBackfillTests
{
    private static async Task<PostgresDb?> DatabaseAsync(bool postgres) => postgres ? await PostgresDb.CreateAsync() : null;

    private static Task<TestApp> StartAsync(PostgresDb? pg) => TestApp.StartAsync(file: pg is null, postgres: pg?.ConnectionString);

    /// <summary>Writes the renditions as one instance of the app, with a backfill of its own.</summary>
    private static Task<List<ContentImageVariant>> EnsureAsync(TestApp app, TestDbContext db, ContentImage image, bool heal) =>
        ContentImageService<TestDbContext>.EnsureVariantsAsync(db, app.Processor, new VariantBackfill(time: app.Time), app.Store, image.Id, image.StoredPath, CancellationToken.None, heal);

    private static Task<List<ContentImageVariant>> RowsAsync(TestApp app) =>
        app.WithDbAsync(db => db.Set<ContentImageVariant>().AsNoTracking().ToListAsync());

    private static IEnumerable<string> Ids(IEnumerable<ContentImageVariant> rows) => rows.Select(r => r.Id).Order(StringComparer.Ordinal);

    /// <summary>Uploads an image. The file of 768 is then gone, and 1366 has no row, so a rewrite updates one row and adds one.</summary>
    private static async Task<ContentImage> UploadWithTwoLostRenditionsAsync(TestApp app)
    {
        var image = await app.WithServiceAsync((images, _) => images.CreateAsync(new MemoryStream(TestImages.Png(1600, 900)), "photo.png", "u1"));
        await app.WithDbAsync(async db =>
        {
            foreach (var row in await db.Set<ContentImageVariant>().Where(v => v.Width == 768 || v.Width == 1366).ToListAsync())
            {
                File.Delete(Path.Combine(app.Root, row.StoredPath));
                if (row.Width == 1366)
                    db.Remove(row);
            }
            return await db.SaveChangesAsync();
        });
        return image;
    }

    /// <summary>Uploads an image and deletes the file of its 768 rendition, so a rewrite only updates that row.</summary>
    private static async Task<ContentImage> UploadWithALostRenditionAsync(TestApp app)
    {
        var image = await app.WithServiceAsync((images, _) => images.CreateAsync(new MemoryStream(TestImages.Png(1600, 900)), "photo.png", "u1"));
        var lost = await app.WithDbAsync(db => db.Set<ContentImageVariant>().SingleAsync(v => v.Width == 768));
        File.Delete(Path.Combine(app.Root, lost.StoredPath));
        return image;
    }

    private static void AssertNoStrayFiles(TestApp app, ContentImage image, List<ContentImageVariant> rows) =>
        Assert.Equal(rows.Select(r => r.StoredPath).Append(image.StoredPath).Order(StringComparer.Ordinal), app.Files().Order(StringComparer.Ordinal));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_backfill_that_another_instance_saved_first_returns_the_stored_renditions(bool postgres)
    {
        await using var pg = await DatabaseAsync(postgres);
        await using var app = await StartAsync(pg);
        var id = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var image = await app.WithDbAsync(db => db.Set<ContentImage>().AsNoTracking().SingleAsync(i => i.Id == id));
        List<ContentImageVariant> theirs = [];
        await using var other = app.Open();
        await using var db = app.Open(new BeforeFirstSave(async () => theirs = await EnsureAsync(app, other, image, heal: false)));

        var ours = await EnsureAsync(app, db, image, heal: false);

        var rows = await RowsAsync(app);
        Assert.Equal(4, theirs.Count);
        Assert.Equal(Ids(theirs), Ids(rows));
        Assert.Equal(Ids(rows), Ids(ours));
        AssertNoStrayFiles(app, image, rows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rewrite_whose_new_width_another_instance_saved_first_returns_the_stored_renditions(bool postgres)
    {
        await using var pg = await DatabaseAsync(postgres);
        await using var app = await StartAsync(pg);
        var image = await UploadWithTwoLostRenditionsAsync(app);
        List<ContentImageVariant> theirs = [];
        await using var other = app.Open();
        await using var db = app.Open(new BeforeFirstSave(async () => theirs = await EnsureAsync(app, other, image, heal: true)));

        var ours = await EnsureAsync(app, db, image, heal: true);

        var rows = await RowsAsync(app);
        Assert.Equal([384, 640, 768, 1024, 1366, 1600], rows.Select(r => r.Width).Order());
        Assert.Equal(Ids(theirs), Ids(rows));
        Assert.Equal(Ids(rows), Ids(ours));
        Assert.Equal(rows.Select(r => r.StoredPath).Order(StringComparer.Ordinal), ours.Select(r => r.StoredPath).Order(StringComparer.Ordinal));
        AssertNoStrayFiles(app, image, rows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rewrite_that_adds_a_width_and_cannot_save_leaves_the_rows_and_is_not_tried_again_for_a_while(bool postgres)
    {
        await using var pg = await DatabaseAsync(postgres);
        await using var app = await StartAsync(pg);
        var image = await UploadWithTwoLostRenditionsAsync(app);
        var before = await RowsAsync(app);
        var backfill = new VariantBackfill(time: app.Time);
        await using var db = app.Open(new FailingSaves { Fail = true });

        var result = await ContentImageService<TestDbContext>.EnsureVariantsAsync(db, app.Processor, backfill, app.Store, image.Id, image.StoredPath, CancellationToken.None, heal: true);

        Assert.Empty(result);
        Assert.True(backfill.HealFailedRecently(image.Id));
        var rows = await RowsAsync(app);
        Assert.Equal(before.Select(r => (r.Id, r.StoredPath)).Order(), rows.Select(r => (r.Id, r.StoredPath)).Order());
        Assert.Equal(rows.Count(r => r.Width != 768), app.Files().Length - 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rewrite_keeps_its_new_file_for_a_rendition_that_the_other_instance_could_not_write(bool postgres)
    {
        await using var pg = await DatabaseAsync(postgres);
        await using var app = await TestApp.StartAsync(file: pg is null, postgres: pg?.ConnectionString, flaky: true);
        var image = await UploadWithTwoLostRenditionsAsync(app);
        await using var other = app.Open();
        await using var db = app.Open(new BeforeFirstSave(async () =>
        {
            app.Flaky.Refuse = "768.webp";
            await EnsureAsync(app, other, image, heal: true);
            app.Flaky.Refuse = null;
        }));

        var ours = await EnsureAsync(app, db, image, heal: true);

        var rows = await RowsAsync(app);
        Assert.Equal([384, 640, 768, 1024, 1366, 1600], rows.Select(r => r.Width).Order());
        Assert.Equal(rows.Select(r => (r.Id, r.StoredPath)).Order(), ours.Select(r => (r.Id, r.StoredPath)).Order());
        Assert.All(ours, r => Assert.True(File.Exists(Path.Combine(app.Root, r.StoredPath)), $"The file of {r.Width} is gone."));
        AssertNoStrayFiles(app, image, rows);
    }

    [Fact]
    public async Task A_backfill_whose_commit_reply_is_lost_keeps_the_files_of_the_rows_it_committed()
    {
        await using var pg = await PostgresDb.CreateAsync();
        var lose = new LoseCommitReply();
        await using var app = await TestApp.StartAsync(postgres: pg.ConnectionString, interceptor: lose, retryOnFailure: true);
        var id = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var image = await app.WithDbAsync(db => db.Set<ContentImage>().AsNoTracking().SingleAsync(i => i.Id == id));
        lose.Armed = true;

        var ours = await app.WithDbAsync(db => EnsureAsync(app, db, image, heal: false));

        Assert.False(lose.Armed);
        var rows = await RowsAsync(app);
        Assert.Equal(4, rows.Count);
        Assert.Equal(Ids(rows), Ids(ours));
        Assert.All(ours, r => Assert.True(File.Exists(Path.Combine(app.Root, r.StoredPath)), $"The file of {r.Width} is gone."));
        AssertNoStrayFiles(app, image, rows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rewrite_that_fails_after_its_new_width_is_saved_keeps_the_file_of_that_width(bool postgres)
    {
        await using var pg = await DatabaseAsync(postgres);
        await using var app = await StartAsync(pg);
        var image = await UploadWithTwoLostRenditionsAsync(app);
        await using var db = app.Open(new FailRenditionUpdates { Fail = true });

        Assert.Empty(await EnsureAsync(app, db, image, heal: true));

        var rows = await RowsAsync(app);
        Assert.Equal([384, 640, 768, 1024, 1366, 1600], rows.Select(r => r.Width).Order());
        Assert.True(File.Exists(Path.Combine(app.Root, rows.Single(r => r.Width == 1366).StoredPath)), "The file of 1366 is gone.");
        Assert.Equal(rows.Count(r => r.Width != 768), app.Files().Length - 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_instances_that_rewrite_the_same_lost_rendition_keep_one_new_file_and_return_the_stored_renditions(bool postgres)
    {
        await using var pg = await DatabaseAsync(postgres);
        await using var app = await StartAsync(pg);
        var image = await UploadWithALostRenditionAsync(app);
        List<ContentImageVariant> theirs = [];
        await using var other = app.Open();
        await using var db = app.Open(new BeforeFirstSave(async () => theirs = await EnsureAsync(app, other, image, heal: true)));

        var ours = await EnsureAsync(app, db, image, heal: true);

        var rows = await RowsAsync(app);
        Assert.Equal(6, rows.Count);
        Assert.Equal(rows.Select(r => (r.Id, r.StoredPath)).Order(), theirs.Select(r => (r.Id, r.StoredPath)).Order());
        Assert.Equal(rows.Select(r => (r.Id, r.StoredPath)).Order(), ours.Select(r => (r.Id, r.StoredPath)).Order());
        AssertNoStrayFiles(app, image, rows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rewrite_of_an_image_that_another_instance_deletes_first_leaves_no_files(bool postgres)
    {
        await using var pg = await DatabaseAsync(postgres);
        await using var app = await StartAsync(pg);
        var image = await UploadWithALostRenditionAsync(app);
        await using var db = app.Open(new BeforeFirstSave(() => app.WithServiceAsync(async (images, other) =>
        {
            await images.DeleteAsync(await other.Set<ContentImage>().Include(i => i.Variants).SingleAsync(i => i.Id == image.Id));
            return 0;
        })));

        var ours = await EnsureAsync(app, db, image, heal: true);

        Assert.Empty(ours);
        Assert.Empty(await RowsAsync(app));
        Assert.Empty(app.Files());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_delete_of_an_image_whose_lost_rendition_another_instance_rewrote_after_the_load_deletes_every_file(bool postgres)
    {
        await using var pg = await DatabaseAsync(postgres);
        await using var app = await StartAsync(pg);
        var image = await UploadWithALostRenditionAsync(app);

        await app.WithServiceAsync(async (images, db) =>
        {
            var loaded = await db.Set<ContentImage>().Include(i => i.Variants).SingleAsync(i => i.Id == image.Id);
            await using var other = app.Open();
            Assert.Equal(6, (await EnsureAsync(app, other, image, heal: true)).Count);
            await images.DeleteAsync(loaded);
            return 0;
        });

        Assert.Empty(await RowsAsync(app));
        Assert.Empty(app.Files());
    }

    [Fact]
    public async Task A_backfill_that_PostgreSQL_ends_in_a_deadlock_tries_again_and_returns_the_other_instances_renditions()
    {
        var timeout = TimeSpan.FromSeconds(10);
        await using var pg = await PostgresDb.CreateAsync();
        // This backfill checks for a deadlock first and so is the session PostgreSQL ends. The other instance
        // waits much longer before it checks.
        await using (var setup = new NpgsqlConnection(pg.ConnectionString))
        {
            await setup.OpenAsync();
            var name = new NpgsqlConnectionStringBuilder(pg.ConnectionString).Database;
            await using var command = new NpgsqlCommand($"ALTER DATABASE \"{name}\" SET deadlock_timeout = '2s'", setup);
            await command.ExecuteNonQueryAsync();
        }
        await using var app = await StartAsync(pg);
        var id = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var image = await app.WithDbAsync(db => db.Set<ContentImage>().AsNoTracking().SingleAsync(i => i.Id == id));
        var hold = new HoldRenditionInsert();
        await using var db = app.Open(hold);
        await using var other = app.Open();
        Task AddAsync(int width)
        {
            other.Add(new ContentImageVariant { ContentImageId = id, Width = width, StoredPath = $"theirs-{width}.webp" });
            return other.SaveChangesAsync();
        }

        var ours = EnsureAsync(app, db, image, heal: false);
        var order = await hold.Inserting.Task.WaitAsync(timeout);
        await using var transaction = await other.Database.BeginTransactionAsync();
        await other.Database.ExecuteSqlRawAsync("SET deadlock_timeout = '1min'");
        // The other instance takes the width this backfill inserts last, and then the one it inserts first.
        await AddAsync(order[^1]);
        hold.Release.SetResult();
        await PostgresOrphanCleanupTests.WaitForLockAsync(pg, ours);
        await AddAsync(order[0]).WaitAsync(timeout);
        await PostgresOrphanCleanupTests.WaitForLockAsync(pg, ours);
        foreach (var width in order[1..^1])
            await AddAsync(width);
        await transaction.CommitAsync();

        var result = await ours.WaitAsync(timeout);
        var rows = await RowsAsync(app);
        Assert.Equal(4, order.Count);
        Assert.Equal(order.Order(), rows.Select(r => r.Width).Order());
        Assert.Equal(Ids(rows), Ids(result));
        Assert.Equal([image.StoredPath], app.Files());
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rewrite_that_meets_the_other_instances_renditions_with_a_width_still_lost_is_not_tried_again_for_a_while(bool postgres)
    {
        await using var pg = await DatabaseAsync(postgres);
        await using var app = await TestApp.StartAsync(file: pg is null, postgres: pg?.ConnectionString, flaky: true);
        var image = await UploadWithTwoLostRenditionsAsync(app);
        app.Flaky.Refuse = "768.webp";
        var backfill = new VariantBackfill(time: app.Time);
        await using var other = app.Open();
        await using var db = app.Open(new BeforeFirstSave(() => EnsureAsync(app, other, image, heal: true)));

        var ours = await ContentImageService<TestDbContext>.EnsureVariantsAsync(db, app.Processor, backfill, app.Store, image.Id, image.StoredPath, CancellationToken.None, heal: true);

        Assert.Equal((await RowsAsync(app)).Select(r => r.Id).Order(StringComparer.Ordinal), Ids(ours));
        Assert.True(backfill.HealFailedRecently(image.Id));
    }
}
