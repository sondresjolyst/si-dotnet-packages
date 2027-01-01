# SjolystInnovation.AppKit.Storage.Images

This package handles the images that site content shows, such as photos in recipes and galleries. It
saves uploads, records their dimensions, writes resized WebP renditions, and serves the best fit for
each browser with long-lived cache headers. It also deletes images that nothing references any more.
Use it when admins upload photos that visitors see on every page load. It builds on
`SjolystInnovation.AppKit.Storage` and keeps its rows in the `ContentImages` and
`ContentImageVariants` tables.

```sh
dotnet add package SjolystInnovation.AppKit.Storage.Images
```

The package targets .NET 11 (`net11.0`), so your app must target .NET 11 or later.

The package depends on SkiaSharp and on its Linux native assets without dependencies, so it runs in a
slim Linux container as well as on Windows and macOS.

## Get started

Your `DbContext` maps the tables with `AddAppKitContentImages`, and your own entities reference
`ContentImage`.

```csharp
using Microsoft.EntityFrameworkCore;
using SjolystInnovation.AppKit.Storage.Images;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<ApplicationDbContext>(o =>
    o.UseNpgsql(builder.Configuration.GetConnectionString("Default")));
builder.Services.AddAuthentication();
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("Admin", p => p.RequireRole("Admin"));
builder.Services.AddAppKitContentImages<ApplicationDbContext>(builder.Configuration.GetSection("Storage"));

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();

app.MapAppKitContentImages<ApplicationDbContext>("/api/content-images");

app.Run();

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : DbContext(options)
{
    public DbSet<RecipeImage> RecipeImages => Set<RecipeImage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.AddAppKitContentImages();
        modelBuilder.Entity<RecipeImage>()
            .HasOne(i => i.ContentImage).WithMany().HasForeignKey(i => i.ContentImageId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class RecipeImage
{
    public int Id { get; set; }
    public required string ContentImageId { get; set; }
    public ContentImage? ContentImage { get; set; }
}
```

```json
"Storage": {
  "ImagesPath": "/data/images",
  "MaxImageBytes": 5242880
}
```

| Call | What it does |
| --- | --- |
| `AddAppKitContentImages` on `ModelBuilder` | Maps `ContentImage` and `ContentImageVariant` to their tables. |
| `AddAppKitContentImages<TContext>` on `IServiceCollection` | Registers `IContentImageService` and the image store, with options from a configuration section or a callback. |
| `MapAppKitContentImages<TContext>` | Maps the image endpoints. |

The mapping keeps the columns, lengths, and cascading foreign key of the existing `ContentImages`
schema. Your app keeps its own migrations.

`ContentImageVariants` has a unique index on `ContentImageId` and `Width`. It replaces the index on
`ContentImageId` alone. An app that moves to this version adds a migration for it in the same pull
request, because EF Core 9 and later refuse to migrate while the model has changes no migration
covers. Rows that repeat an image and width make the index fail, so the migration deletes them first.
On PostgreSQL, put this at the start of `Up`, before the index changes:

```csharp
migrationBuilder.Sql("""
    LOCK TABLE "ContentImageVariants" IN SHARE ROW EXCLUSIVE MODE;
    DELETE FROM "ContentImageVariants" a
    USING "ContentImageVariants" b
    WHERE a."ContentImageId" = b."ContentImageId" AND a."Width" = b."Width" AND a."Id" > b."Id";
    """);
```

The lock keeps a running older release from inserting a repeated row before the index exists.
The files of the deleted rows stay in the image directory. A kept row whose file is gone is written
again on the next request that serves it.

Every option binds from the section you pass. To set them in code instead, pass a callback, as in
`AddAppKitContentImages<ApplicationDbContext>(o => o.Quality = 75)`. Widths in configuration replace
the default list instead of adding to it.

| Option | Default | Meaning |
| --- | --- | --- |
| `ImagesPath` | `/data/images` | The directory for the originals and their renditions. |
| `MaxImageBytes` | 5 MB | The largest upload. |
| `Widths` | 384, 640, 768, 1024, 1366, 1600 | The rendition widths below the image's own width. |
| `MaxWidth` | 2000 | The widest rendition. A wider image gets one at this width as its largest. |
| `Quality` | 80 | The WebP quality from 1 to 100. |
| `MaxSourceDimension` | 8000 | The longest side of the bitmap that renditions are made from, at most 16383. A larger baseline JPEG or opaque lossy WebP image is decoded at a reduced size. Any other larger image is refused. |
| `MaxSourcePixels` | 40,000,000 | The most pixels of the bitmap that renditions are made from. A larger baseline JPEG or opaque lossy WebP image is decoded at a reduced size. Any other larger image is refused. It counts the bitmap only, not the memory a decode takes. |
| `MaxDecodeBytes` | 224 MiB | The most memory one image may take to decode and convert, as estimated from its header, from 48 MiB up. A larger JPEG or WebP image is decoded at a reduced size. An image still over it gets narrower renditions, and is refused only when its decoder and bitmap alone take more. |
| `MaxTotalDecodeBytes` | 224 MiB | The most estimated memory of all decodes at the same time. A decode waits until it fits beside the others. |
| `MaxImageDimension` | 32768 | The longest side of an image that is accepted at all. A larger image is refused before it is decoded. |
| `MaxImagePixels` | 250,000,000 | The most pixels of an image that is accepted at all, above the 200 megapixels of the largest phone cameras. A larger image is refused before it is decoded. |
| `MaxConcurrentDecodes` | 2 | The most images decoded and encoded at the same time, whatever their memory. |

The app fails to start with a blank `ImagesPath`, a `MaxImageBytes` below 1, a `Quality` outside 1 to
100, a `MaxWidth`, `MaxSourceDimension`, `MaxSourcePixels`, `MaxImageDimension`, `MaxImagePixels`,
`MaxConcurrentDecodes`, `MaxDecodeBytes`, or `MaxTotalDecodeBytes` that is not positive, a
`MaxSourceDimension` over 16383, the largest side a WebP image can have, or a `MaxDecodeBytes` below
48 MiB or over `MaxTotalDecodeBytes`. The image store is also a keyed `IAppKitFileStore` named
`AppKitContentImages.StoreName`.

## Endpoints

`MapAppKitContentImages` maps these routes under its prefix, which defaults to `/api/content-images`:

| Route | Who | What it does |
| --- | --- | --- |
| `GET {id}?w=` | Everyone | Answers the image. See the serving section. |
| `GET {id}.webp?w=` | Everyone | Answers the WebP rendition picked by `w`, whatever the client accepts. See the serving section. |
| `GET dimensions?ids=` | Everyone | Answers `id`, `width`, and `height` for up to 100 comma-separated ids. An image without recorded dimensions is measured once and the result kept. Unknown ids and images that cannot be decoded are left out. |
| `POST` with a form `file` | `Policy` | Saves the image with its renditions and answers `{ id, url }`. The URL is `PublicBase` and the id. A refused file answers a validation problem keyed by `file`, with the reason as the title too. |
| `DELETE {id}` | `Policy` | Deletes the image, its renditions, and their files, and answers `204`. |

| Option | Default | Meaning |
| --- | --- | --- |
| `Policy` | `Admin` | What uploading and deleting require. |
| `PublicBase` | `/content-images` | The path in front of the id in the upload answer, where your site serves the images. |

## Serving

Every image answer has `X-Content-Type-Options: nosniff`. Answers from `GET {id}` also have
`Vary: Accept`.

- If the browser accepts `image/webp`, it gets the smallest rendition at least `w` pixels wide, or the
  largest rendition when none is that wide or `w` is missing. The answer is cached for a year as
  `immutable`, because a new upload always gets a new id.
- If an image has no renditions, as for images stored before every upload got them, the first WebP
  request writes them. A baseline JPEG or opaque lossy WebP image over `MaxSourceDimension`,
  `MaxSourcePixels`, or `MaxDecodeBytes` is decoded at a reduced size for them. Until they are written, and for an image that cannot be decoded, the
  original is cached for one hour, so the browser can pick up the renditions later.
- If the chosen rendition's file is gone from the store, the request writes the missing widths again.
  A rendition whose file is gone is dropped instead when its width is no longer made. If the rewrite
  fails, the next best rendition is served, cached for one hour, or the original when no rendition file
  is left. The rewrite is then not tried again for five minutes.
- Any other browser gets the original, cached for a year as `immutable`.

`GET {id}.webp` ignores `Accept` and answers every client as a browser that accepts WebP. Use it for a
client that does not send `Accept: image/webp`, or where a URL needs a file extension.

Once a request starts decoding an image for its renditions, the work goes on for up to two minutes
even when the browser goes away, so the next request finds it saved. A request that goes away while it
waits for a decode does not start one. When the app stops, the work stops and its new files are
deleted.

An image that cannot be decoded, or is over the size limits, is remembered, so later requests do not
decode or measure it again. The package remembers the last 1024 such images.
A passing error, such as a failed write or a failed database save, deletes the new renditions again.
After a first write the next request tries once more. After a rewrite of lost renditions the next try
waits five minutes. The package remembers the last 1024 such images.

The per-image lock and both memories hold within one process. With more than one replica, two
processes can write renditions for the same image at the same time. The renditions saved first are
kept, and the other process deletes its new files and serves those. For a new width the unique index
on image and width decides which process is first. A lost rendition takes a new file only while its
row still points at the lost one.

## Images

Uploads are PNG, JPEG, WebP, or GIF, told apart by their first bytes. AVIF is refused, because the
SkiaSharp build cannot decode it. Every upload gets its WebP renditions before it is saved. An upload
that gets none is refused, and its file is deleted again.

The size comes from the image header before any pixels are decoded. An image over `MaxImageDimension`
or `MaxImagePixels` is refused outright.

A baseline JPEG, with all its color components in one scan, and an opaque lossy WebP decode in rows at
a reduced size. They decode at the smallest power-of-two reduction that keeps them at least `MaxWidth`
wide. A 200 megapixel phone photo decodes at an eighth of its size. When that size is over
`MaxSourceDimension`, `MaxSourcePixels`, or `MaxDecodeBytes`, any JPEG decodes at the largest of the
scales 1/8 to 7/8 that fits, and a WebP at the largest size that fits. Other images keep their full size
in memory while they decode, whatever the scale: PNG, GIF, progressive or multi-scan JPEG, and lossless,
transparent, or animated WebP. The package reads which kind an upload is from its bytes, and refuses one
of these over `MaxSourceDimension` or `MaxSourcePixels`. A JPEG or WebP file with any irregular
structure, such as stray bytes between JPEG segments, a RIFF size that does not match the file, or a
JPEG that ends before its end marker, counts as one of these. The WebP check seeks through the file, so
it needs a seekable stream, and a WebP image read from any other stream counts as one of these too. An
animated GIF gets renditions of its first frame.

### Memory

Before it decodes an image, the package estimates from the header the most memory the decode and the
renditions take. The estimate counts the decoder's own memory, such as the coefficients of a progressive
JPEG, the rows of an interlaced PNG, or the prefix code tables of a lossless WebP, the bitmap, and the
WebP encoder for the largest rendition. The encoder takes the most for noisy images, and more again for
noisy transparency, and the estimate counts that, so most images take well under their estimate. Only a
JPEG, a gray or RGB PNG without a tRNS chunk, and an opaque lossy WebP count as opaque. An
image whose estimate is over `MaxDecodeBytes` at every size it can decode at gets narrower renditions,
down to the widest that fits. It is refused only when its decoder and bitmap alone take more, and a
lossless WebP whose header the package cannot read is refused too. A decode waits until its estimate fits
in `MaxTotalDecodeBytes` beside the decodes that run, so small images convert side by side and large ones
one at a time.

Reading the headers takes memory outside these limits: up to twice `MaxConcurrentDecodes` headers are
read at once, and for a WebP the decoder holds the whole file while the package reads one lossless chunk
of it at a time, so this is at most about four times `MaxConcurrentDecodes` times `MaxImageBytes`.

The defaults leave room for an app of about 200 MiB in a 512 MiB container. With them, the widest
rendition is at most about 7 megapixels, so a photo taller than about twice its width gets a narrower
widest rendition. In a larger container, raise both limits. With 1 GiB, 512 MiB for each suits an app
of the same size.

Dimensions and renditions follow the EXIF orientation, all eight of them, so a portrait photo from a
phone is stored as portrait. Widths count as displayed, so a phone photo taken upright still gets a
rendition `MaxWidth` pixels wide. If a width fails, the renditions already written are deleted again.

## The service

`IContentImageService` is for your own endpoints, such as a form that saves a cover image.

- `CreateAsync` saves an upload, records its dimensions, writes its renditions, and adds the rows in
  one save. It throws `AppKitFileRefusedException` when the upload gets no renditions. If the
  renditions or the save fail, it deletes the files again.
- `DeleteAsync` deletes an image's rows first and its files after, so a failure leaves stray files
  rather than rows that point at nothing.
- `DeleteOrphansAsync` takes the ids of images that may have lost their last reference and deletes the
  ones that no row references. It checks every foreign key to `ContentImage` in your model, apart from
  the renditions' own, so a new table that references images needs no change here. Call it after
  the change that dropped the references is committed. It throws `InvalidOperationException` inside
  an open transaction, because it deletes the files once its own commit succeeds.

`DeleteOrphansAsync` checks the references and deletes the rows in one transaction. On PostgreSQL it
locks the candidate image rows first. A reference that another request saves at the same time then
either keeps its image, or fails with a foreign key violation once the image is gone. A deadlock with
such a save ends the attempt, and the cleanup makes up to three attempts. On SQLite the transaction
takes the database write lock, so another save waits for the busy timeout and then fails with
SQLITE_BUSY.
Other server databases get the transaction without a lock. The cleanup also waits for any rendition
write of its candidate images, so it never misses a file such a write saves.

`DeleteOrphansAsync` does not support owned EF types that reference `ContentImage`. It throws
`NotSupportedException` for them.

## Storage usage

The images live in the file store `AppKitContentImages.StoreName`, so `IAppKitStorageUsage` from
`SjolystInnovation.AppKit.Storage` measures them, together with any other store you name:

```csharp
var usage = await storageUsage.GetAsync([AppKitContentImages.StoreName]);
```

## Links

- [Source code](https://github.com/sondresjolyst/si-dotnet-packages/tree/main/src/SjolystInnovation.AppKit.Storage.Images)
- [Changelog](https://github.com/sondresjolyst/si-dotnet-packages/blob/main/src/SjolystInnovation.AppKit.Storage.Images/CHANGELOG.md)
- [All AppKit packages](https://github.com/sondresjolyst/si-dotnet-packages/blob/main/README.md)
