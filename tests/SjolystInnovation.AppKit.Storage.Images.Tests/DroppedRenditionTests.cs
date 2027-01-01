using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SjolystInnovation.AppKit.Tests;
using Xunit;

namespace SjolystInnovation.AppKit.Storage.Images.Tests;

/// <summary>
/// Before the first delete of rendition rows once <see cref="Lost"/> is set, points the row that has that file at
/// <see cref="Winner"/>, as another instance that rewrote the row first would.
/// </summary>
public sealed class OvertakeBeforeDelete : DbCommandInterceptor
{
    public const string Winner = "winner.webp";

    public string? Lost { get; set; }

    public bool Overtook { get; private set; }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await OvertakeAsync(command, cancellationToken);
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await OvertakeAsync(command, cancellationToken);
        return result;
    }

    private async Task OvertakeAsync(DbCommand command, CancellationToken cancellationToken)
    {
        if (Overtook || Lost is null || !command.CommandText.Contains("DELETE FROM \"ContentImageVariants\"", StringComparison.Ordinal))
            return;
        Overtook = true;
        await using var side = command.Connection!.CreateCommand();
        side.Transaction = command.Transaction;
        side.CommandText = "UPDATE \"ContentImageVariants\" SET \"StoredPath\" = @winner WHERE \"StoredPath\" = @lost";
        var winner = side.CreateParameter();
        (winner.ParameterName, winner.Value) = ("@winner", Winner);
        var old = side.CreateParameter();
        (old.ParameterName, old.Value) = ("@lost", Lost);
        side.Parameters.Add(winner);
        side.Parameters.Add(old);
        await side.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>A heal that drops a lost rendition whose width is no longer made, and providers without SQL.</summary>
public class DroppedRenditionTests
{
    private static async Task<PostgresDb?> DatabaseAsync(bool postgres) => postgres ? await PostgresDb.CreateAsync() : null;

    private static Task<List<ContentImageVariant>> RowsAsync(TestApp app, string imageId) =>
        app.WithDbAsync(db => db.Set<ContentImageVariant>().AsNoTracking().Where(v => v.ContentImageId == imageId).ToListAsync());

    /// <summary>Uploads an image whose 1366 rendition is lost and relabelled 1300, a width that is no longer made.</summary>
    private static async Task<(ContentImage Image, ContentImageVariant Dropped)> UploadWithAnUnmadeLostWidthAsync(TestApp app)
    {
        var image = await app.WithServiceAsync((images, _) => images.CreateAsync(new MemoryStream(TestImages.Png(1600, 900)), "photo.png", "u1"));
        var dropped = await app.WithDbAsync(db => db.Set<ContentImageVariant>().AsNoTracking().SingleAsync(v => v.Width == 1366));
        await app.Store.DeleteAsync(dropped.StoredPath);
        await app.WithDbAsync(db => db.Set<ContentImageVariant>().Where(v => v.Id == dropped.Id).ExecuteUpdateAsync(u => u.SetProperty(v => v.Width, 1300)));
        await File.WriteAllBytesAsync(Path.Combine(app.Root, OvertakeBeforeDelete.Winner), [1]);
        return (image, dropped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_drop_of_a_width_no_longer_made_keeps_the_row_another_instance_rewrote_first(bool postgres)
    {
        await using var pg = await DatabaseAsync(postgres);
        var overtake = new OvertakeBeforeDelete();
        await using var app = await TestApp.StartAsync(file: pg is null, postgres: pg?.ConnectionString, interceptor: overtake);
        var (image, dropped) = await UploadWithAnUnmadeLostWidthAsync(app);
        overtake.Lost = dropped.StoredPath;

        var result = await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(
            db, app.Processor, app.Backfill, app.Store, image.Id, image.StoredPath, CancellationToken.None, heal: true));

        Assert.True(overtake.Overtook);
        var rows = await RowsAsync(app, image.Id);
        Assert.Equal(OvertakeBeforeDelete.Winner, rows.Single(r => r.Id == dropped.Id).StoredPath);
        Assert.Equal([384, 640, 768, 1024, 1300, 1366, 1600], rows.Select(r => r.Width).Order());
        Assert.Equal(rows.Select(r => r.StoredPath).Order(), result.Select(r => r.StoredPath).Order());
        Assert.Equal(rows.Select(r => r.StoredPath).Append(image.StoredPath).Order(), app.Files().Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_heal_whose_new_width_another_instance_saved_first_still_drops_the_width_no_longer_made(bool postgres)
    {
        await using var pg = await DatabaseAsync(postgres);
        await using var app = await TestApp.StartAsync(file: pg is null, postgres: pg?.ConnectionString);
        var (image, _) = await UploadWithAnUnmadeLostWidthAsync(app);
        await using var other = app.Open();
        await using var db = app.Open(new BeforeFirstSave(async () =>
        {
            other.Add(new ContentImageVariant { ContentImageId = image.Id, Width = 1366, StoredPath = OvertakeBeforeDelete.Winner });
            await other.SaveChangesAsync();
        }));

        var result = await ContentImageService<TestDbContext>.EnsureVariantsAsync(
            db, app.Processor, app.Backfill, app.Store, image.Id, image.StoredPath, CancellationToken.None, heal: true);

        var rows = await RowsAsync(app, image.Id);
        Assert.Equal([384, 640, 768, 1024, 1366, 1600], rows.Select(r => r.Width).Order());
        Assert.Equal(OvertakeBeforeDelete.Winner, rows.Single(r => r.Width == 1366).StoredPath);
        Assert.Equal(rows.Select(r => r.StoredPath).Order(), result.Select(r => r.StoredPath).Order());
        Assert.Equal(rows.Select(r => r.StoredPath).Append(image.StoredPath).Order(), app.Files().Order());
    }

    [Fact]
    public async Task A_heal_on_a_provider_without_SQL_rewrites_a_lost_rendition_and_drops_one_no_longer_made()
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
