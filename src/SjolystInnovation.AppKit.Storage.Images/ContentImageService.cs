using System.Data;
using System.Data.Common;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace SjolystInnovation.AppKit.Storage.Images;

/// <summary>
/// The options for content images. <see cref="ImagesPath"/> and <see cref="MaxImageBytes"/> bind from the
/// same <c>Storage</c> keys the apps already use.
/// </summary>
public sealed class AppKitContentImagesOptions
{
    /// <summary>The directory the images and their renditions are kept in. Defaults to <c>/data/images</c>.</summary>
    public string ImagesPath { get; set; } = "/data/images";

    /// <summary>The largest upload in bytes. Defaults to 5 MB.</summary>
    public long MaxImageBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>
    /// The widths in pixels that renditions are made at, below the image's own width. Defaults to 384, 640,
    /// 768, 1024, 1366, and 1600.
    /// </summary>
    public IReadOnlyList<int> Widths { get; set; } = [384, 640, 768, 1024, 1366, 1600];

    /// <summary>The widest rendition in pixels. A wider image gets a rendition at this width as its largest. Defaults to 2000.</summary>
    public int MaxWidth { get; set; } = 2000;

    /// <summary>The WebP quality from 1 to 100. Defaults to 80.</summary>
    public int Quality { get; set; } = 80;

    /// <summary>
    /// The longest side in pixels of the bitmap that renditions are made from, at most 16383, the WebP limit.
    /// A larger baseline JPEG or opaque lossy WebP image is decoded at a reduced size. Any other larger image
    /// is refused. Defaults to 8000.
    /// </summary>
    public int MaxSourceDimension { get; set; } = 8000;

    /// <summary>
    /// The most pixels, width times height, of the bitmap that renditions are made from. A larger baseline
    /// JPEG or opaque lossy WebP image is decoded at a reduced size. Any other larger image is refused.
    /// Defaults to 40,000,000. This limit counts the bitmap only. <see cref="MaxDecodeBytes"/> bounds the memory.
    /// </summary>
    public long MaxSourcePixels { get; set; } = 40_000_000;

    /// <summary>
    /// The most memory in bytes that one image may take to decode and convert, as estimated from its header
    /// before any pixels are decoded. The estimate counts the decoder's own memory, the bitmap, and the WebP
    /// encoder for the largest rendition. A JPEG or WebP image over it is decoded at a reduced size. An image
    /// still over it gets narrower renditions, and it is refused only when its decoder and bitmap alone take
    /// more. From 48 MiB to <see cref="MaxTotalDecodeBytes"/>. Defaults to 224 MiB.
    /// </summary>
    public long MaxDecodeBytes { get; set; } = 224 * 1024 * 1024;

    /// <summary>
    /// The most estimated memory in bytes of all decodes that run at the same time. A decode waits until its
    /// estimate fits beside the others, so small images convert side by side and large ones one at a time.
    /// Defaults to 224 MiB, which leaves room for the app in a 512 MiB container.
    /// </summary>
    public long MaxTotalDecodeBytes { get; set; } = 224 * 1024 * 1024;

    /// <summary>
    /// The longest side in pixels of an image that is accepted at all, read from its header. A larger image
    /// is refused before it is decoded. Defaults to 32768.
    /// </summary>
    public int MaxImageDimension { get; set; } = 32768;

    /// <summary>
    /// The most pixels, width times height, of an image that is accepted at all, read from its header. A
    /// larger image is refused before it is decoded. Defaults to 250,000,000, above the 200 megapixels of
    /// the largest phone cameras.
    /// </summary>
    public long MaxImagePixels { get; set; } = 250_000_000;

    /// <summary>The most images decoded and encoded at the same time, whatever their memory. Defaults to 2.</summary>
    public int MaxConcurrentDecodes { get; set; } = 2;
}

/// <summary>Creates and deletes content images with their files and renditions.</summary>
public interface IContentImageService
{
    /// <summary>
    /// Saves an upload, records its dimensions, writes its WebP renditions, and adds the rows. An upload that
    /// gets no renditions is refused. If the renditions or the rows fail, the files are deleted again.
    /// </summary>
    /// <param name="content">The upload.</param>
    /// <param name="fileName">The client's file name.</param>
    /// <param name="userId">The id of the user who uploads the image.</param>
    /// <param name="cancellationToken">A token that cancels the upload.</param>
    /// <returns>The saved image with its renditions.</returns>
    /// <exception cref="AppKitFileRefusedException">
    /// When the file is empty, too large, not a PNG, JPEG, WebP, or GIF image, over the pixel limits, or cannot
    /// be converted to WebP.
    /// </exception>
    Task<ContentImage> CreateAsync(Stream content, string fileName, string? userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes an image and its renditions. The rows go first, so a failure leaves files that nothing
    /// points at instead of rows that point at nothing.
    /// </summary>
    /// <param name="image">The image to delete.</param>
    /// <param name="cancellationToken">A token that cancels the delete.</param>
    Task DeleteAsync(ContentImage image, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the images among <paramref name="ids"/> that no row references any more. Every foreign key
    /// to <see cref="ContentImage"/> in your model counts, apart from the renditions' own. Call it after
    /// the change that dropped the references is saved and committed. The check and the delete run in one
    /// transaction. On PostgreSQL the candidate rows are locked first, so a reference that another request
    /// saves at the same time either keeps its image or fails on its foreign key. On SQLite the transaction
    /// takes the write lock, so another save waits for the busy timeout and then fails with SQLITE_BUSY.
    /// Other server databases get the transaction without a lock. The files are deleted after the commit.
    /// </summary>
    /// <param name="ids">The ids of images that may have lost their last reference.</param>
    /// <param name="cancellationToken">A token that cancels the cleanup.</param>
    /// <returns>The number of images deleted.</returns>
    /// <exception cref="InvalidOperationException">When the context has a transaction open.</exception>
    /// <exception cref="NotSupportedException">When an owned type references <see cref="ContentImage"/>.</exception>
    Task<int> DeleteOrphansAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default);
}

/// <summary>Registers the content image services.</summary>
public static class AppKitContentImages
{
    /// <summary>The key of the <see cref="IAppKitFileStore"/> that holds the images and their renditions.</summary>
    public const string StoreName = "content-images";

    // The longest side a WebP image can have.
    private const int MaxWebpDimension = 16383;

    /// <summary>The kinds of upload that SkiaSharp decodes, so each one gets WebP renditions.</summary>
    internal const AppKitFileKinds ContentImageKinds = AppKitFileKinds.Png | AppKitFileKinds.Jpeg | AppKitFileKinds.WebP | AppKitFileKinds.Gif;

    /// <summary>
    /// Registers <see cref="IContentImageService"/> on <typeparamref name="TContext"/> and the image store, with
    /// <see cref="AppKitContentImagesOptions"/> bound from <paramref name="section"/>, usually <c>Storage</c>.
    /// </summary>
    /// <typeparam name="TContext">Your app's <c>DbContext</c>, which calls <see cref="ContentImagesModelBuilderExtensions.AddAppKitContentImages"/>.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="section">The configuration section with <c>ImagesPath</c> and <c>MaxImageBytes</c>.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddAppKitContentImages<TContext>(this IServiceCollection services, IConfigurationSection section)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(section);
        return services.AddAppKitContentImages<TContext>(o =>
        {
            section.Bind(o);
            // The binder adds configured widths to the default list. Configured widths replace it instead.
            var widths = section.GetSection(nameof(AppKitContentImagesOptions.Widths));
            if (widths.Exists())
                o.Widths = widths.Get<int[]>() ?? [];
        });
    }

    /// <summary>
    /// Registers <see cref="IContentImageService"/> on <typeparamref name="TContext"/> and the image store. The
    /// app fails to start with a blank path, a size limit below 1 byte, a quality outside 1 to 100, a limit that
    /// is not positive, a <see cref="AppKitContentImagesOptions.MaxSourceDimension"/> over 16383, or a
    /// <see cref="AppKitContentImagesOptions.MaxDecodeBytes"/> below 48 MiB or over
    /// <see cref="AppKitContentImagesOptions.MaxTotalDecodeBytes"/>.
    /// </summary>
    /// <typeparam name="TContext">Your app's <c>DbContext</c>, which calls <see cref="ContentImagesModelBuilderExtensions.AddAppKitContentImages"/>.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">A callback that sets the options. Without it, the defaults apply.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddAppKitContentImages<TContext>(this IServiceCollection services, Action<AppKitContentImagesOptions>? configure = null)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<AppKitContentImagesOptions>()
            .Configure(o => configure?.Invoke(o))
            .Validate(o => !string.IsNullOrWhiteSpace(o.ImagesPath), "Storage:ImagesPath is required.")
            .Validate(o => o.MaxImageBytes > 0, "Storage:MaxImageBytes must be positive.")
            .Validate(o => o.Quality is >= 1 and <= 100, "The WebP quality must be from 1 to 100.")
            .Validate(o => o.MaxWidth > 0 && o.MaxSourceDimension > 0 && o.MaxSourcePixels > 0 && o.MaxImageDimension > 0 && o.MaxImagePixels > 0,
                "MaxWidth, MaxSourceDimension, MaxSourcePixels, MaxImageDimension, and MaxImagePixels must be positive.")
            .Validate(o => o.MaxSourceDimension <= MaxWebpDimension, "MaxSourceDimension must be at most 16383, the WebP limit.")
            .Validate(o => o.MaxConcurrentDecodes > 0 && o.MaxDecodeBytes > 0 && o.MaxTotalDecodeBytes > 0,
                "MaxConcurrentDecodes, MaxDecodeBytes, and MaxTotalDecodeBytes must be positive.")
            .Validate(o => o.MaxDecodeBytes <= o.MaxTotalDecodeBytes, "MaxDecodeBytes must be at most MaxTotalDecodeBytes.")
            .Validate(o => o.MaxDecodeBytes >= ImageProcessor.MinimumDecodeBytes, "MaxDecodeBytes must be at least 48 MiB.")
            .ValidateOnStart();
        services.AddAppKitFileStore(StoreName, _ => { });
        services.AddOptions<AppKitFileStoreOptions>(StoreName)
            .Configure<IOptions<AppKitContentImagesOptions>>((store, images) =>
            {
                store.Path = images.Value.ImagesPath;
                store.MaxBytes = images.Value.MaxImageBytes;
                store.Allowed = ContentImageKinds;
            });
        services.TryAddSingleton<ImageProcessor>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<VariantBackfill>();
        services.TryAddScoped<IContentImageService, ContentImageService<TContext>>();
        return services;
    }
}

internal sealed class ContentImageService<TContext>(
    TContext db,
    [FromKeyedServices(AppKitContentImages.StoreName)] IAppKitFileStore store,
    ImageProcessor processor,
    VariantBackfill backfill) : IContentImageService
    where TContext : DbContext
{
    private const string NpgsqlProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string DeadlockDetected = "40P01";
    private const int MaxDeadlockAttempts = 3;

    private static readonly MethodInfo ReferencedMethod =
        typeof(ContentImageService<TContext>).GetMethod(nameof(ReferencedAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    public async Task<ContentImage> CreateAsync(Stream content, string fileName, string? userId, CancellationToken cancellationToken = default)
    {
        var stored = await store.SaveAsync(content, fileName, cancellationToken);
        var variants = new List<GeneratedVariant>();
        try
        {
            var dimensions = (await processor.ProbeAsync(stored.StoredPath, cancellationToken)).Dimensions;
            var generated = await processor.GenerateWebpVariantsAsync(stored.StoredPath, cancellationToken);
            variants.AddRange(generated.Variants);
            // Every stored image has renditions, so the WebP route always answers WebP.
            if (variants.Count == 0)
                throw new AppKitFileRefusedException(generated.Refusal ?? ImageProcessor.NotConverted);
            var image = new ContentImage
            {
                FileName = stored.FileName,
                ContentType = stored.ContentType,
                SizeBytes = stored.SizeBytes,
                StoredPath = stored.StoredPath,
                Width = dimensions?.Width ?? 0,
                Height = dimensions?.Height ?? 0,
                UploadedByUserId = userId,
            };
            foreach (var variant in variants)
                image.Variants.Add(Row(image.Id, variant));
            db.Set<ContentImage>().Add(image);
            await db.SaveChangesAsync(cancellationToken);
            return image;
        }
        catch
        {
            // Without its row, nothing would ever find these files again. The cleanup runs even after a cancel.
            await store.DeleteAsync(stored.StoredPath, CancellationToken.None);
            foreach (var variant in variants)
                await store.DeleteAsync(variant.StoredPath, CancellationToken.None);
            throw;
        }
    }

    public async Task DeleteAsync(ContentImage image, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        List<string> paths;
        // The lock keeps a rewrite of lost renditions from saving new paths between the read and the delete.
        using (await backfill.LockAsync(image.Id, cancellationToken))
        {
            paths = await db.Set<ContentImageVariant>()
                .Where(v => v.ContentImageId == image.Id)
                .Select(v => v.StoredPath)
                .ToListAsync(cancellationToken);
            paths.AddRange(image.Variants.Select(v => v.StoredPath));
            paths.Add(image.StoredPath);

            db.Set<ContentImage>().Remove(image);
            await db.SaveChangesAsync(cancellationToken);
        }

        // The rows are gone, so the files go too, even after a cancel.
        foreach (var path in paths.Distinct())
            await store.DeleteAsync(path, CancellationToken.None);
    }

    public async Task<int> DeleteOrphansAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var candidates = ids.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        if (candidates.Count == 0)
            return 0;
        // The files go once the rows are committed. Inside the caller's transaction they would go before
        // that commit, and a rollback would leave rows whose files are gone.
        if (db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("DeleteOrphansAsync cannot run inside an open transaction. Call it after the commit.");

        var foreignKeys = ReferencingForeignKeys(db.Model).ToList();
        // The image locks keep a rewrite of lost renditions from saving new paths between the load and the
        // delete. They are taken in id order, so two cleanups with overlapping ids cannot deadlock.
        var locks = new List<IDisposable>();
        try
        {
            foreach (var id in candidates.Order(StringComparer.Ordinal))
                locks.Add(await backfill.LockAsync(id, cancellationToken));
            return await DeleteOrphansLockedAsync(candidates, foreignKeys, cancellationToken);
        }
        finally
        {
            foreach (var held in locks)
                held.Dispose();
        }
    }

    private async Task<int> DeleteOrphansLockedAsync(List<string> candidates, List<IForeignKey> foreignKeys, CancellationToken cancellationToken)
    {
        // The files of every image an attempt tried to delete. A later attempt deletes those files too
        // when the row is gone, as after a commit whose reply never arrived.
        var tried = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var (deleted, paths) = await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await DeleteOrphansOnceAsync(candidates, foreignKeys, tried, ct);
                }
                catch (Exception ex) when (attempt < MaxDeadlockAttempts && IsDeadlock(ex))
                {
                    // PostgreSQL ended this attempt to break a deadlock with another save. The rows are
                    // locked again from the start.
                }
            }
        }, cancellationToken);

        // Rows first: a failure above leaves the files in place, which the next cleanup picks up. Deleting
        // the files first would leave rows that point at nothing.
        foreach (var path in paths)
            await store.DeleteAsync(path, CancellationToken.None);
        return deleted;
    }

    /// <summary>
    /// One attempt at the cleanup in its own transaction. Returns the number of images deleted and the files
    /// to delete after the commit.
    /// </summary>
    private async Task<(int Deleted, List<string> Paths)> DeleteOrphansOnceAsync(
        List<string> candidates, List<IForeignKey> foreignKeys, Dictionary<string, List<string>> tried, CancellationToken ct)
    {
        var relational = db.Database.IsRelational();
        var npgsql = db.Database.ProviderName == NpgsqlProvider;
        var before = new Dictionary<object, EntityState>(ReferenceEqualityComparer.Instance);
        List<ContentImage> orphans = [];
        try
        {
            await using var transaction = !relational ? null
                : npgsql ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
                : await db.Database.BeginTransactionAsync(ct);
            // A save that sets a foreign key to an image takes a key share lock on its row, which this
            // lock waits for. A reference saved before the lock is counted below, and one saved after
            // it fails on its foreign key once the image is gone.
            if (npgsql)
                await db.Database.ExecuteSqlRawAsync(LockSql(db), [candidates.ToArray()], ct);

            var referenced = new HashSet<string>(StringComparer.Ordinal);
            foreach (var foreignKey in foreignKeys)
            {
                var dependent = foreignKey.DeclaringEntityType;
                var property = foreignKey.Properties.Single().Name;
                var query = (Task<List<string>>)ReferencedMethod.MakeGenericMethod(dependent.ClrType)
                    .Invoke(null, [db, dependent, property, candidates, ct])!;
                referenced.UnionWith(await query);
            }

            var orphanIds = candidates.Where(id => !referenced.Contains(id)).ToHashSet(StringComparer.Ordinal);
            if (orphanIds.Count > 0)
            {
                foreach (var entry in db.ChangeTracker.Entries().Where(e => e.Entity is ContentImage or ContentImageVariant))
                    before[entry.Entity] = entry.State;
                orphans = await db.Set<ContentImage>()
                    .Include(i => i.Variants)
                    .Where(i => orphanIds.Contains(i.Id))
                    .ToListAsync(ct);
            }

            // An image an earlier attempt tried to delete that this attempt did not load. Its row may be
            // gone because that attempt's commit went through.
            var loaded = orphans.Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
            var earlier = tried.Keys.Where(id => !loaded.Contains(id)).ToList();
            var gone = earlier.Count == 0 ? earlier
                : earlier.Except(await db.Set<ContentImage>().Where(i => earlier.Contains(i.Id)).Select(i => i.Id).ToListAsync(ct), StringComparer.Ordinal).ToList();
            foreach (var orphan in orphans)
                tried[orphan.Id] = orphan.Variants.Select(v => v.StoredPath).Append(orphan.StoredPath).ToList();

            if (orphans.Count > 0)
            {
                db.Set<ContentImage>().RemoveRange(orphans);
                await db.SaveChangesAsync(ct);
            }
            // Once the rows are saved, a cancel must not stop the commit that the file cleanup waits for.
            if (transaction is not null)
                await transaction.CommitAsync(CancellationToken.None);
            return (orphans.Count, orphans.Select(o => o.Id).Concat(gone).SelectMany(id => tried[id]).ToList());
        }
        catch
        {
            // The next attempt counts again, so it must not find these rows still marked for deletion.
            // Entities the caller was tracking go back to their earlier state. A save that went through
            // has already let go of its entities.
            foreach (var entity in orphans.SelectMany(o => o.Variants.Cast<object>().Append(o)))
            {
                if (db.Entry(entity).State == EntityState.Detached)
                    continue;
                if (before.TryGetValue(entity, out var state))
                    db.Entry(entity).State = state;
                else
                    db.Entry(entity).State = EntityState.Detached;
            }
            throw;
        }
    }

    /// <summary>Whether PostgreSQL ended the statement to break a deadlock, anywhere in the exception chain.</summary>
    private static bool IsDeadlock(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is DbException { SqlState: DeadlockDetected })
                return true;
        }
        return false;
    }

    /// <summary>
    /// Builds the statement that locks the candidate image rows, in key order so that two cleanups take
    /// their locks in the same order. Its one parameter is the array of candidate ids.
    /// </summary>
    private static string LockSql(DbContext db)
    {
        var imageType = db.Model.FindEntityType(typeof(ContentImage))!;
        var table = StoreObjectIdentifier.Table(imageType.GetTableName()!, imageType.GetSchema());
        var sql = db.GetService<ISqlGenerationHelper>();
        var key = Raw(sql.DelimitIdentifier(imageType.FindPrimaryKey()!.Properties.Single().GetColumnName(table)!));
        return $"SELECT {key} FROM {Raw(sql.DelimitIdentifier(table.Name, table.Schema))} WHERE {key} = ANY({{0}}) ORDER BY {key} FOR UPDATE";
    }

    /// <summary>Escapes the braces in an identifier, which the raw SQL methods read as parameter placeholders.</summary>
    private static string Raw(string identifier) => identifier.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal);

    /// <summary>Finds the foreign keys that reference <see cref="ContentImage"/>, apart from the renditions' own.</summary>
    internal static IEnumerable<IForeignKey> ReferencingForeignKeys(IModel model)
    {
        var imageType = model.FindEntityType(typeof(ContentImage))
            ?? throw new InvalidOperationException("The DbContext does not map ContentImage. Call modelBuilder.AddAppKitContentImages().");
        foreach (var foreignKey in imageType.GetReferencingForeignKeys())
        {
            if (foreignKey.DeclaringEntityType.ClrType == typeof(ContentImageVariant))
                continue;
            if (foreignKey.DeclaringEntityType.IsOwned())
                throw new NotSupportedException($"{foreignKey.DeclaringEntityType.DisplayName()} is an owned type that references ContentImage. The orphan cleanup cannot query it.");
            yield return foreignKey;
        }
    }

    private static Task<List<string>> ReferencedAsync<TEntity>(DbContext db, IEntityType type, string property, List<string> ids, CancellationToken cancellationToken)
        where TEntity : class
    {
        var set = type.HasSharedClrType ? db.Set<TEntity>(type.Name) : db.Set<TEntity>();
        return set
            .Where(e => ids.Contains(EF.Property<string>(e, property)))
            .Select(e => EF.Property<string>(e, property))
            .Distinct()
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Gets an image's renditions and writes them first when it has none, as for images uploaded before
    /// renditions existed. With <paramref name="heal"/> set, the renditions whose files are gone are written
    /// again, and such a rendition is dropped when its width is no longer made. An image that failed to
    /// decode before is not tried again, and a failed rewrite waits <see cref="VariantBackfill.HealRetryAfter"/>.
    /// The waits for the image's lock and for room to decode follow <paramref name="cancellationToken"/>. Once
    /// the room is held, the decode finishes within <see cref="VariantBackfill.WriteTimeout"/> even when the
    /// request goes away, and it stops when the app stops. The rows are saved without a token, so a save that
    /// went through is never undone by deleting its files. When another instance of the app saved renditions
    /// at the same widths first, its rows are returned, and the files written here that no row references
    /// are deleted.
    /// </summary>
    internal static async Task<List<ContentImageVariant>> EnsureVariantsAsync(
        DbContext db, ImageProcessor processor, VariantBackfill backfill, IAppKitFileStore store, string imageId, string storedPath, CancellationToken cancellationToken,
        bool heal = false)
    {
        if (backfill.HasFailed(imageId) || (heal && backfill.HealFailedRecently(imageId)))
            return [];
        using var _ = await backfill.LockAsync(imageId, cancellationToken);
        var generated = new List<GeneratedVariant>();
        var rows = new List<ContentImageVariant>();
        List<ContentImageVariant> existing = [];
        var decoding = false;
        try
        {
            existing = await db.Set<ContentImageVariant>().Where(v => v.ContentImageId == imageId).ToListAsync(cancellationToken);
            // A request that waited for the lock does not try again what the request before it just failed.
            if (backfill.HasFailed(imageId) || (heal && backfill.HealFailedRecently(imageId)))
                return existing;
            var missing = new List<ContentImageVariant>();
            if (heal)
            {
                foreach (var row in existing)
                {
                    if (!await store.ExistsAsync(row.StoredPath, cancellationToken))
                        missing.Add(row);
                }
            }
            if (existing.Count > 0 && missing.Count == 0)
                return existing;

            VariantResult result;
            var plan = await processor.PlanAsync(storedPath, cancellationToken);
            // A heal writes the missing widths, and any width the plan makes that has no row, such as a
            // narrower widest rendition when the memory limit no longer takes the old one.
            var only = existing.Count == 0 ? null : missing.Select(m => m.Width)
                .Concat(processor.PlannedWidths(plan).Where(w => existing.All(r => r.Width != w)))
                .Distinct()
                .ToList();
            using (await processor.WaitForDecodeSlotAsync(plan, cancellationToken))
            {
                decoding = true;
                using var timeout = new CancellationTokenSource(backfill.WriteTimeout, backfill.Time);
                using var work = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, backfill.Stopping);
                result = await processor.GenerateInSlotAsync(plan, work.Token, only);
            }
            generated.AddRange(result.Variants);
            if (existing.Count == 0)
            {
                if (generated.Count == 0)
                {
                    // Only a file that cannot be decoded is remembered. A passing error gets another try.
                    if (result.Undecodable)
                        backfill.RememberFailure(imageId);
                    return [];
                }
                rows.AddRange(generated.Select(g => Row(imageId, g)));
                db.Set<ContentImageVariant>().AddRange(rows);
                return await SaveOrFindStoredAsync(db, store, imageId, rows, existing, [], [], generated) ?? rows;
            }

            if (result.Undecodable)
            {
                backfill.RememberFailure(imageId);
                return existing;
            }

            // Each missing rendition takes the new file of its width. One whose width the options no longer
            // make for this original is dropped. One that was not written stays, and the rewrite counts as failed.
            var decoded = result.Widths.Count > 0;
            var failed = !decoded;
            var rewrites = new List<Rewrite>();
            var drops = new List<Drop>();
            var dropped = new HashSet<int>();
            foreach (var row in missing)
            {
                var fresh = generated.FirstOrDefault(g => g.Width == row.Width);
                if (fresh is not null)
                    rewrites.Add(new Rewrite(row.Id, row.StoredPath, fresh));
                else if (decoded && !result.Widths.Contains(row.Width))
                {
                    drops.Add(new Drop(row.Id, row.StoredPath));
                    dropped.Add(row.Width);
                }
                else
                    failed = true;
            }
            // A width the plan makes that had no row gets one.
            rows.AddRange(generated.Where(g => existing.All(r => r.Width != g.Width)).Select(g => Row(imageId, g)));
            db.Set<ContentImageVariant>().AddRange(rows);
            if (await SaveOrFindStoredAsync(db, store, imageId, rows, existing, rewrites, drops, generated) is { } stored)
            {
                var lostPaths = missing.ToDictionary(m => m.Id, m => m.StoredPath, StringComparer.Ordinal);
                var incomplete = only!.Any(w => !dropped.Contains(w) && stored.All(s => s.Width != w))
                    || stored.Any(s => lostPaths.TryGetValue(s.Id, out var lost) && s.StoredPath == lost);
                if (incomplete)
                    backfill.RememberHealFailure(imageId);
                else
                    backfill.ForgetHealFailure(imageId);
                return stored;
            }
            generated.Clear();
            if (failed)
                backfill.RememberHealFailure(imageId);
            else
                backfill.ForgetHealFailure(imageId);
            return [.. existing.Where(r => db.Entry(r).State != EntityState.Detached), .. rows];
        }
#pragma warning disable CA1031 // The original still serves. A failed backfill must not fail the request.
        catch (Exception)
#pragma warning restore CA1031
        {
            // No row records these renditions, so their files go too.
            Detach(db, rows, existing);
            await DeleteAsync(store, generated);
            // A request that went away before its decode started tried nothing, so nothing is remembered.
            if (!decoding && cancellationToken.IsCancellationRequested)
                throw;
            if (heal && decoding)
                backfill.RememberHealFailure(imageId);
            return [];
        }
    }

    /// <summary>
    /// Saves the added renditions, then points each lost rendition in <paramref name="rewrites"/> at the file
    /// written here for its width and deletes each one in <paramref name="drops"/>. When the save fails and
    /// renditions at every added width are stored by then, or a lost rendition no longer points at its lost
    /// file, another instance wrote them at the same time, or a retry of this save found its own rows. The
    /// stored renditions are returned then, and the files written here that no stored row references are
    /// deleted. Returns null when every write went through. Any other failure is thrown.
    /// </summary>
    private static async Task<List<ContentImageVariant>?> SaveOrFindStoredAsync(
        DbContext db, IAppKitFileStore store, string imageId, List<ContentImageVariant> added, List<ContentImageVariant> existing,
        List<Rewrite> rewrites, List<Drop> drops, List<GeneratedVariant> generated)
    {
        List<ContentImageVariant> stored;
        try
        {
            await SaveVariantsAsync(db);
        }
        catch (DbUpdateException) when (added.Count > 0)
        {
            Detach(db, added, existing);
            stored = await StoredVariantsAsync(db, imageId);
            if (added.Any(a => stored.All(s => s.Width != a.Width)))
                throw;
            return await RewriteStoredAsync(db, store, imageId, stored, rewrites, drops, generated);
        }
        // The saved rows keep their files even when a rewrite below fails.
        generated.RemoveAll(g => added.Any(a => a.StoredPath == g.StoredPath));
        var overtaken = false;
        foreach (var rewrite in rewrites)
            overtaken |= !await RewriteAsync(db, existing.Single(r => r.Id == rewrite.Id), rewrite, generated);
        foreach (var drop in drops)
            overtaken |= !await DropAsync(db, existing.Single(r => r.Id == drop.Id), drop);
        if (!overtaken)
            return null;
        Detach(db, added, existing);
        stored = await StoredVariantsAsync(db, imageId);
        return await RewriteStoredAsync(db, store, imageId, stored, rewrites, drops, generated);
    }

    /// <summary>
    /// Points each stored rendition that still has its lost file at the file written here, or deletes it when
    /// its width is no longer made, deletes the files written here that no stored row references, and returns
    /// the stored renditions.
    /// </summary>
    private static async Task<List<ContentImageVariant>> RewriteStoredAsync(
        DbContext db, IAppKitFileStore store, string imageId, List<ContentImageVariant> stored, List<Rewrite> rewrites, List<Drop> drops,
        List<GeneratedVariant> generated)
    {
        var overtaken = false;
        var deleted = false;
        foreach (var row in stored)
        {
            if (rewrites.FirstOrDefault(r => r.Id == row.Id && r.LostPath == row.StoredPath) is { } rewrite)
                overtaken |= !await RewriteAsync(db, row, rewrite, generated);
            else if (drops.FirstOrDefault(d => d.Id == row.Id && d.LostPath == row.StoredPath) is { } drop)
            {
                deleted = true;
                overtaken |= !await DropAsync(db, row, drop);
            }
        }
        if (overtaken || deleted)
        {
            Detach(db, stored, []);
            stored = await StoredVariantsAsync(db, imageId);
        }
        var kept = stored.Select(s => s.StoredPath).ToHashSet(StringComparer.Ordinal);
        generated.RemoveAll(g => kept.Contains(g.StoredPath));
        await DeleteAsync(store, generated);
        return stored;
    }

    /// <summary>
    /// Points <paramref name="row"/> at its new file, only while its row still points at the lost file. Returns
    /// false when another instance changed or deleted the row first. A new file that its row now references
    /// leaves <paramref name="generated"/>.
    /// </summary>
    private static async Task<bool> RewriteAsync(DbContext db, ContentImageVariant row, Rewrite rewrite, List<GeneratedVariant> generated)
    {
        var (id, lost, fresh) = (rewrite.Id, rewrite.LostPath, rewrite.Fresh);
        if (!db.Database.IsRelational())
        {
            // A provider without SQL has no conditional update, so the change tracker saves the row as read.
            (row.StoredPath, row.SizeBytes) = (fresh.StoredPath, fresh.SizeBytes);
            await db.SaveChangesAsync(CancellationToken.None);
            generated.Remove(fresh);
            return true;
        }
        var updated = await db.Set<ContentImageVariant>()
            .Where(v => v.Id == id && v.StoredPath == lost)
            .ExecuteUpdateAsync(u => u.SetProperty(v => v.StoredPath, fresh.StoredPath).SetProperty(v => v.SizeBytes, fresh.SizeBytes), CancellationToken.None);
        if (updated == 0)
            return false;
        generated.Remove(fresh);
        var entry = db.Entry(row);
        entry.CurrentValues.SetValues(new { fresh.StoredPath, fresh.SizeBytes });
        entry.OriginalValues.SetValues(entry.CurrentValues);
        return true;
    }

    /// <summary>
    /// Deletes <paramref name="row"/>, a lost rendition whose width is no longer made, only while its row still
    /// points at the lost file. Returns false when another instance changed or deleted the row first.
    /// </summary>
    private static async Task<bool> DropAsync(DbContext db, ContentImageVariant row, Drop drop)
    {
        if (!db.Database.IsRelational())
        {
            // A provider without SQL has no conditional delete, so the change tracker deletes the row as read.
            db.Remove(row);
            await db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        var (id, lost) = (drop.Id, drop.LostPath);
        var deleted = await db.Set<ContentImageVariant>()
            .Where(v => v.Id == id && v.StoredPath == lost)
            .ExecuteDeleteAsync(CancellationToken.None);
        db.Entry(row).State = EntityState.Detached;
        return deleted > 0;
    }

    private static async Task SaveVariantsAsync(DbContext db)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await db.SaveChangesAsync(CancellationToken.None);
                return;
            }
            catch (Exception ex) when (attempt < MaxDeadlockAttempts && IsDeadlock(ex))
            {
                // Two instances insert the renditions of one image in their own orders and can deadlock on the
                // unique index. The next attempt waits for the other's commit and then meets its rows.
            }
        }
    }

    private static Task<List<ContentImageVariant>> StoredVariantsAsync(DbContext db, string imageId) =>
        db.Set<ContentImageVariant>().Where(v => v.ContentImageId == imageId).ToListAsync(CancellationToken.None);

    /// <summary>A rendition whose file is gone, by row id and lost path, and the file written here for its width.</summary>
    private sealed record Rewrite(string Id, string LostPath, GeneratedVariant Fresh);

    /// <summary>A rendition whose file is gone and whose width is no longer made, by row id and lost path.</summary>
    private sealed record Drop(string Id, string LostPath);

    private static void Detach(DbContext db, IEnumerable<ContentImageVariant> rows, IEnumerable<ContentImageVariant> existing)
    {
        foreach (var row in rows.Concat(existing))
            db.Entry(row).State = EntityState.Detached;
    }

    private static async Task DeleteAsync(IAppKitFileStore store, List<GeneratedVariant> generated)
    {
        foreach (var variant in generated)
            await store.DeleteAsync(variant.StoredPath, CancellationToken.None);
        generated.Clear();
    }

    private static ContentImageVariant Row(string imageId, GeneratedVariant variant) =>
        new() { ContentImageId = imageId, Width = variant.Width, StoredPath = variant.StoredPath, SizeBytes = variant.SizeBytes };
}
