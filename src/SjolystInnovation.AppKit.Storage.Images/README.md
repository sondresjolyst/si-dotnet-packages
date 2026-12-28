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

The mapping keeps the columns, lengths, index, and cascading foreign key of the existing
`ContentImages` schema, so a new migration for an app that already has `Width` and `Height` on
`ContentImages` is empty. Your app keeps its own migrations.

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
| `MaxSourceDimension` | 8000 | The longest side of the bitmap that renditions are made from. A larger baseline JPEG or opaque lossy WebP image is decoded at a reduced size. Any other larger image is refused. |
| `MaxSourcePixels` | 40,000,000 | The most pixels of the bitmap that renditions are made from. A larger baseline JPEG or opaque lossy WebP image is decoded at a reduced size. Any other larger image is refused. |
| `MaxImageDimension` | 32768 | The longest side of an image that is accepted at all. A larger image is refused before it is decoded. |
| `MaxImagePixels` | 250,000,000 | The most pixels of an image that is accepted at all, above the 200 megapixels of the largest phone cameras. A larger image is refused before it is decoded. |
| `MaxConcurrentDecodes` | 2 | The most images decoded and encoded at the same time, which bounds the memory they take. |

The app fails to start with a blank `ImagesPath`, a `MaxImageBytes` below 1, a `Quality` outside 1 to
100, or a `MaxWidth`, `MaxSourceDimension`, `MaxSourcePixels`, `MaxImageDimension`, `MaxImagePixels`, or
`MaxConcurrentDecodes` that is not positive. The image store is also a keyed `IAppKitFileStore` named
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
  request writes them. A baseline JPEG or opaque lossy WebP image over `MaxSourceDimension` or
  `MaxSourcePixels` is decoded at a reduced size for them. Until they are written, and for an image that cannot be decoded, the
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
processes can write renditions for the same image at the same time. See
[issue 235](https://github.com/sondresjolyst/si-dotnet-packages/issues/235).

## Images

Uploads are PNG, JPEG, WebP, or GIF, told apart by their first bytes. AVIF is refused, because the
SkiaSharp build cannot decode it. Every upload gets its WebP renditions before it is saved. An upload
that gets none is refused, and its file is deleted again.

The size comes from the image header before any pixels are decoded. An image over `MaxImageDimension`
or `MaxImagePixels` is refused outright.

A baseline JPEG, with all its color components in one scan, and an opaque lossy WebP decode in rows at
a reduced size. They decode smaller when they are much wider than `MaxWidth`, or when their full size
is over `MaxSourceDimension` or `MaxSourcePixels`. A 200 megapixel phone photo decodes at an eighth of
its size. Other images keep their full size in memory while they decode, whatever the scale: PNG, GIF,
progressive or multi-scan JPEG, and lossless, transparent, or animated WebP. The package reads which
kind an upload is from its bytes, and refuses one of these over `MaxSourceDimension` or
`MaxSourcePixels`. A JPEG or WebP file with any irregular structure, such as stray bytes between JPEG
segments or a RIFF size that does not match the file, counts as one of these. An animated GIF gets renditions of its first frame.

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
