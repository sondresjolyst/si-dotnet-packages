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

/// <summary>Gives the new rendition rows ids in width order, rising or falling, so the order of the inserts is known.</summary>
public sealed class InsertInWidthOrder(bool falling) : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        var db = eventData.Context!;
        foreach (var entry in db.ChangeTracker.Entries<ContentImageVariant>().Where(e => e.State == EntityState.Added).ToList())
        {
            var variant = entry.Entity;
            entry.State = EntityState.Detached;
            variant.Id = (falling ? 9999 - variant.Width : variant.Width).ToString("D4", System.Globalization.CultureInfo.InvariantCulture).PadRight(32, '0');
            db.Add(variant);
        }
        return ValueTask.FromResult(result);
    }
}

/// <summary>
/// Runs the first three rendition inserts of two contexts in lockstep. With the rows inserted in opposite
/// width orders, the third inserts wait for each other and PostgreSQL ends one save to break the deadlock.
/// The other save's commit then waits until the ended save has read the rows again, or for a few seconds.
/// </summary>
public sealed class DeadlockTwoInserts : DbCommandInterceptor, IDbTransactionInterceptor
{
    private const int Steps = 3;
    private readonly Dictionary<DbContext, int> _inserts = [];
    private readonly int[] _arrived = new int[Steps];
    private readonly TaskCompletionSource[] _step = [.. Enumerable.Range(0, Steps).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))];
    private readonly TaskCompletionSource _deadlocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _readAgain = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DbContext? _ended;

    public bool Deadlocked => Volatile.Read(ref _ended) is not null;

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await LockstepAsync(command, eventData.Context!);
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await LockstepAsync(command, eventData.Context!);
        return result;
    }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context == Volatile.Read(ref _ended) && command.CommandText.Contains("FROM \"ContentImageVariants\"", StringComparison.Ordinal))
            _readAgain.TrySetResult();
        return ValueTask.FromResult(result);
    }

    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        if (eventData.Exception is DbException { SqlState: "40P01" } && Interlocked.CompareExchange(ref _ended, eventData.Context, null) is null)
            _deadlocked.TrySetResult();
        return Task.CompletedTask;
    }

    public async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        try
        {
            // The ended save reports its deadlock only after this save can go on, so this commit waits for that first.
            await _deadlocked.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            if (Volatile.Read(ref _ended) != eventData.Context)
                await _readAgain.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
        }
        catch (TimeoutException)
        {
            // The ended save tried again instead of reading, and its insert waits for this commit.
        }
        return result;
    }

    private async Task LockstepAsync(DbCommand command, DbContext db)
    {
        if (!command.CommandText.Contains("INSERT INTO \"ContentImageVariants\"", StringComparison.Ordinal))
            return;
        int step;
        lock (_inserts)
        {
            step = _inserts.GetValueOrDefault(db);
            _inserts[db] = step + 1;
        }
        if (step >= Steps)
            return;
        if (Interlocked.Increment(ref _arrived[step]) == 2)
            _step[step].TrySetResult();
        await _step[step].Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
}

/// <summary>
/// Before the first command that contains <paramref name="statement"/> and names one of <see cref="Lost"/>,
/// points that row at <see cref="Winner"/>, as another instance that rewrote the row first would.
/// </summary>
public sealed class OvertakeFirst(string statement) : DbCommandInterceptor
{
    public const string Winner = "winner.webp";

    public IReadOnlyCollection<string> Lost { get; set; } = [];

    public string? Overtaken { get; private set; }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Overtaken is null && command.CommandText.Contains(statement, StringComparison.Ordinal)
            && command.Parameters.Cast<DbParameter>().Select(p => p.Value as string).FirstOrDefault(v => v is not null && Lost.Contains(v)) is { } path)
        {
            Overtaken = path;
            await using var side = command.Connection!.CreateCommand();
            side.Transaction = command.Transaction;
            side.CommandText = "UPDATE \"ContentImageVariants\" SET \"StoredPath\" = @winner WHERE \"StoredPath\" = @lost";
            var winner = side.CreateParameter();
            (winner.ParameterName, winner.Value) = ("@winner", Winner);
            var old = side.CreateParameter();
            (old.ParameterName, old.Value) = ("@lost", path);
            side.Parameters.Add(winner);
            side.Parameters.Add(old);
            await side.ExecuteNonQueryAsync(cancellationToken);
        }
        return result;
    }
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
    public async Task Two_instances_whose_saves_deadlock_both_serve_the_stored_renditions()
    {
        await using var pg = await PostgresDb.CreateAsync();
        await using var app = await TestApp.StartAsync(postgres: pg.ConnectionString);
        var imageId = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var storedPath = await StoredPathAsync(app, imageId);
        var deadlock = new DeadlockTwoInserts();
        TestDbContext Open(bool falling) => new(new DbContextOptionsBuilder<TestDbContext>()
            .UseNpgsql(pg.ConnectionString, o => o.MaxBatchSize(1)).AddInterceptors(deadlock, new InsertInWidthOrder(falling)).Options);
        await using var first = Open(falling: false);
        await using var second = Open(falling: true);

        var results = await Task.WhenAll(new[] { first, second }.Select(db => EnsureAsync(app, db, imageId, storedPath, heal: false))).WaitAsync(Timeout);

        Assert.True(deadlock.Deadlocked);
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
    public async Task A_heal_that_another_instance_overtook_on_one_row_still_rewrites_the_others_and_counts_a_failed_width()
    {
        var overtake = new OvertakeFirst("UPDATE \"ContentImageVariants\"");
        await using var app = await TestApp.StartAsync(flaky: true, interceptor: overtake);
        var imageId = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");
        var storedPath = await StoredPathAsync(app, imageId);
        await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None));
        var before = await RowsAsync(app, imageId);
        var lost = before.Where(r => r.Width != 800).ToDictionary(r => r.StoredPath, r => r.Width);
        foreach (var file in lost.Keys)
            await app.Store.DeleteAsync(file);
        await File.WriteAllBytesAsync(Path.Combine(app.Root, OvertakeFirst.Winner), [1]);
        app.Flaky.Refuse = "384.webp";
        overtake.Lost = lost.Keys;

        var (result, seen) = await app.WithDbAsync(async db =>
        {
            var healed = await ContentImageService<TestDbContext>.EnsureVariantsAsync(db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None, heal: true);
            var width = lost[overtake.Overtaken!];
            var tracked = await db.Set<ContentImageVariant>().SingleAsync(v => v.ContentImageId == imageId && v.Width == width);
            return (healed, tracked.StoredPath);
        });

        Assert.Equal(OvertakeFirst.Winner, seen);
        Assert.True(app.Backfill.HealFailedRecently(imageId));
        var rows = await RowsAsync(app, imageId);
        Assert.Equal(rows.Select(r => r.StoredPath).Order(), result.Select(r => r.StoredPath).Order());
        var rewritten = Assert.Single(rows, r => r.Width != 384 && r.Width != 800 && r.StoredPath != OvertakeFirst.Winner);
        Assert.DoesNotContain(rewritten.StoredPath, lost.Keys);
        Assert.Contains(rows.Single(r => r.Width == 384).StoredPath, lost.Keys);
        Assert.Equal(rows.Where(r => r.Width != 384).Select(r => r.StoredPath).Append(storedPath).Order(), app.Files().Order());
    }

    [Fact]
    public async Task A_drop_of_a_width_no_longer_made_keeps_the_row_another_instance_rewrote_first()
    {
        var overtake = new OvertakeFirst("DELETE FROM \"ContentImageVariants\"");
        await using var app = await TestApp.StartAsync(interceptor: overtake);
        var image = await app.WithServiceAsync((images, _) => images.CreateAsync(new MemoryStream(TestImages.Png(1600, 900)), "photo.png", "u1"));
        var dropped = await app.WithDbAsync(db => db.Set<ContentImageVariant>().SingleAsync(v => v.Width == 1366));
        await app.Store.DeleteAsync(dropped.StoredPath);
        await app.WithDbAsync(db => db.Set<ContentImageVariant>().Where(v => v.Id == dropped.Id).ExecuteUpdateAsync(u => u.SetProperty(v => v.Width, 1300)));
        await File.WriteAllBytesAsync(Path.Combine(app.Root, OvertakeFirst.Winner), [1]);
        overtake.Lost = [dropped.StoredPath];

        await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(
            db, app.Processor, app.Backfill, app.Store, image.Id, image.StoredPath, CancellationToken.None, heal: true));

        Assert.NotNull(overtake.Overtaken);
        var rows = await RowsAsync(app, image.Id);
        Assert.Equal(OvertakeFirst.Winner, rows.Single(r => r.Id == dropped.Id).StoredPath);
        Assert.Equal([384, 640, 768, 1024, 1300, 1366, 1600], rows.Select(r => r.Width).Order());
        Assert.Equal(rows.Select(r => r.StoredPath).Append(image.StoredPath).Order(), app.Files().Order());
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
    public async Task A_heal_on_a_provider_without_SQL_rewrites_a_lost_rendition_and_drops_one_no_longer_made()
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
        List<string> lost;
        await using (var change = new TestDbContext(options))
        {
            var rewritten = await change.Set<ContentImageVariant>().SingleAsync(v => v.Width == 384);
            var dropped = await change.Set<ContentImageVariant>().SingleAsync(v => v.Width == 640);
            lost = [rewritten.StoredPath, dropped.StoredPath];
            foreach (var file in lost)
                await app.Store.DeleteAsync(file);
            dropped.Width = 700;
            await change.SaveChangesAsync();
        }
        await using var db = new TestDbContext(options);

        var result = await ContentImageService<TestDbContext>.EnsureVariantsAsync(db, app.Processor, app.Backfill, app.Store, imageId, storedPath, CancellationToken.None, heal: true);

        Assert.False(app.Backfill.HealFailedRecently(imageId));
        await using var check = new TestDbContext(options);
        var rows = await check.Set<ContentImageVariant>().ToListAsync();
        Assert.Equal([384, 640, 768, 800], rows.Select(r => r.Width).Order());
        Assert.DoesNotContain(rows, r => lost.Contains(r.StoredPath));
        Assert.Equal(rows.Select(r => r.StoredPath).Order(), result.Select(r => r.StoredPath).Order());
        Assert.All(rows, r => Assert.True(File.Exists(Path.Combine(app.Root, r.StoredPath))));
    }
}
