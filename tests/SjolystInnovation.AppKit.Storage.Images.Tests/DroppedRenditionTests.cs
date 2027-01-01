using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace SjolystInnovation.AppKit.Storage.Images.Tests;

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

/// <summary>A heal that drops a lost rendition whose width is no longer made, and providers without SQL.</summary>
public class DroppedRenditionTests
{
    private static Task<List<ContentImageVariant>> RowsAsync(TestApp app, string imageId) =>
        app.WithDbAsync(db => db.Set<ContentImageVariant>().AsNoTracking().Where(v => v.ContentImageId == imageId).ToListAsync());

    /// <summary>Uploads an image whose 1366 rendition is lost and relabelled 1300, a width that is no longer made.</summary>
    private static async Task<(ContentImage Image, ContentImageVariant Dropped)> UploadWithAnUnmadeLostWidthAsync(TestApp app)
    {
        var image = await app.WithServiceAsync((images, _) => images.CreateAsync(new MemoryStream(TestImages.Png(1600, 900)), "photo.png", "u1"));
        var dropped = await app.WithDbAsync(db => db.Set<ContentImageVariant>().AsNoTracking().SingleAsync(v => v.Width == 1366));
        await app.Store.DeleteAsync(dropped.StoredPath);
        await app.WithDbAsync(db => db.Set<ContentImageVariant>().Where(v => v.Id == dropped.Id).ExecuteUpdateAsync(u => u.SetProperty(v => v.Width, 1300)));
        await File.WriteAllBytesAsync(Path.Combine(app.Root, OvertakeFirst.Winner), [1]);
        return (image, dropped);
    }

    [Fact]
    public async Task A_drop_of_a_width_no_longer_made_keeps_the_row_another_instance_rewrote_first()
    {
        var overtake = new OvertakeFirst("DELETE FROM \"ContentImageVariants\"");
        await using var app = await TestApp.StartAsync(interceptor: overtake);
        var (image, dropped) = await UploadWithAnUnmadeLostWidthAsync(app);
        overtake.Lost = [dropped.StoredPath];

        var result = await app.WithDbAsync(db => ContentImageService<TestDbContext>.EnsureVariantsAsync(
            db, app.Processor, app.Backfill, app.Store, image.Id, image.StoredPath, CancellationToken.None, heal: true));

        Assert.NotNull(overtake.Overtaken);
        var rows = await RowsAsync(app, image.Id);
        Assert.Equal(OvertakeFirst.Winner, rows.Single(r => r.Id == dropped.Id).StoredPath);
        Assert.Equal([384, 640, 768, 1024, 1300, 1366, 1600], rows.Select(r => r.Width).Order());
        Assert.Equal(rows.Select(r => r.StoredPath).Order(), result.Select(r => r.StoredPath).Order());
        Assert.Equal(rows.Select(r => r.StoredPath).Append(image.StoredPath).Order(), app.Files().Order());
    }

    [Fact]
    public async Task A_heal_whose_new_width_another_instance_saved_first_still_drops_the_width_no_longer_made()
    {
        await using var app = await TestApp.StartAsync(file: true);
        var (image, _) = await UploadWithAnUnmadeLostWidthAsync(app);
        await using var other = app.Open();
        await using var db = app.Open(new BeforeFirstSave(async () =>
        {
            other.Add(new ContentImageVariant { ContentImageId = image.Id, Width = 1366, StoredPath = OvertakeFirst.Winner });
            await other.SaveChangesAsync();
        }));

        var result = await ContentImageService<TestDbContext>.EnsureVariantsAsync(
            db, app.Processor, app.Backfill, app.Store, image.Id, image.StoredPath, CancellationToken.None, heal: true);

        var rows = await RowsAsync(app, image.Id);
        Assert.Equal([384, 640, 768, 1024, 1366, 1600], rows.Select(r => r.Width).Order());
        Assert.Equal(OvertakeFirst.Winner, rows.Single(r => r.Width == 1366).StoredPath);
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
