using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace SjolystInnovation.AppKit.Storage.Images;

/// <summary>A WebP rendition that <see cref="ImageProcessor"/> wrote to the store.</summary>
internal sealed record GeneratedVariant(int Width, string StoredPath, long SizeBytes);

/// <summary>The outcome of <see cref="ImageProcessor.GenerateWebpVariantsAsync"/>.</summary>
/// <param name="Variants">The renditions written, smallest first.</param>
/// <param name="Undecodable">
/// True when the original cannot be decoded or is over a size limit, so a new try gives the same result.
/// False after a passing error, such as a failed write.
/// </param>
/// <param name="Widths">The widths the options make for this original, empty when it was not decoded.</param>
/// <param name="Refusal">Why an undecodable original was not decoded, worded for the person who uploads it.</param>
internal sealed record VariantResult(IReadOnlyList<GeneratedVariant> Variants, bool Undecodable, IReadOnlyList<int> Widths, string? Refusal = null);

/// <summary>The outcome of <see cref="ImageProcessor.ProbeAsync"/>.</summary>
/// <param name="Dimensions">The dimensions as displayed, or <c>null</c> when the file cannot be read.</param>
/// <param name="Undecodable">True when no codec can read the file. False after an error such as a failed read.</param>
internal sealed record ProbeResult((int Width, int Height)? Dimensions, bool Undecodable);

/// <summary>
/// How <see cref="ImageProcessor"/> decodes a stored original, read from its header before any pixels are
/// decoded. A plan that does not decode holds a refusal, or none after a passing error.
/// </summary>
/// <param name="StoredPath">The stored path of the original.</param>
/// <param name="FullSize">The size in the header.</param>
/// <param name="Size">The size the bitmap is decoded at.</param>
/// <param name="Origin">The EXIF orientation.</param>
/// <param name="Cost">The estimated memory in bytes that the decode and the renditions take.</param>
/// <param name="Refusal">Why the original is not decoded, worded for the person who uploads it.</param>
/// <param name="Decodes">True when the original is decoded.</param>
/// <param name="MaxRenditionWidth">The widest rendition that fits in the memory limit, below what the options make.</param>
/// <param name="Opaque">True when the format cannot carry alpha. The image is then decoded as opaque.</param>
internal sealed record DecodePlan(string StoredPath, SKSizeI FullSize, SKSizeI Size, SKEncodedOrigin Origin, long Cost, string? Refusal, bool Decodes,
    int MaxRenditionWidth = int.MaxValue, bool Opaque = false)
{
    public static DecodePlan Ready(string storedPath, SKSizeI fullSize, SKSizeI size, SKEncodedOrigin origin, long cost, int maxRenditionWidth, bool opaque) =>
        new(storedPath, fullSize, size, origin, cost, null, Decodes: true, maxRenditionWidth, opaque);

    public static DecodePlan Refused(string storedPath, string refusal) =>
        new(storedPath, default, default, default, 0, refusal, Decodes: false);

    public static DecodePlan Failure(string storedPath) =>
        new(storedPath, default, default, default, 0, null, Decodes: false);
}

/// <summary>Reads image dimensions and writes resized WebP renditions with SkiaSharp.</summary>
internal sealed partial class ImageProcessor(
    IOptions<AppKitContentImagesOptions> options,
    [FromKeyedServices(AppKitContentImages.StoreName)] IAppKitFileStore store,
    ILogger<ImageProcessor> logger) : IDisposable
{
    /// <summary>The refusal for an image that no codec can read.</summary>
    internal const string Unreadable = "The image could not be read.";

    /// <summary>The refusal for an image whose renditions failed for a passing reason.</summary>
    internal const string NotConverted = "The image could not be converted to WebP.";

    private const long MB = 1024 * 1024;
    // Measured on top of every decode on Linux and Windows: codec state, small buffers, and what the native
    // allocator keeps between decodes.
    private const long DecodeOverhead = 32 * MB;

    /// <summary>The smallest MaxDecodeBytes the options take: the fixed overhead and room for a small image.</summary>
    internal const long MinimumDecodeBytes = DecodeOverhead + 16 * MB;
    // Measured row buffers of the decoders, per column of the image as stored.
    private const long RowBytesPerColumn = 256;
    private const int BytesPerPixel = 4;

    private readonly AppKitContentImagesOptions _options = options.Value;
    private readonly DecodeBudget _budget = new(options.Value.MaxTotalDecodeBytes, options.Value.MaxConcurrentDecodes);
    // As many threads as decodes may run, so an admitted decode never waits for one.
    private readonly RenderThreads _threads = new(options.Value.MaxConcurrentDecodes);
    // Reading a header holds a WebP file in memory and scans a JPEG to its end, so only a few run at once.
    private readonly SemaphoreSlim _plans = new(2 * options.Value.MaxConcurrentDecodes);
    private int _decodeAttempts;
    private int _probeAttempts;

    /// <summary>The number of requests waiting for room to decode.</summary>
    internal int DecodeWaiters => _budget.Waiting;

    /// <summary>The number of times <see cref="GenerateInSlotAsync"/> ran for a file.</summary>
    internal int DecodeAttempts => Volatile.Read(ref _decodeAttempts);

    /// <summary>The number of times <see cref="ProbeAsync"/> opened a file.</summary>
    internal int ProbeAttempts => Volatile.Read(ref _probeAttempts);

    /// <summary>
    /// Lets the renders and plans that run finish, for up to ten seconds in all, then frees the threads. A plan
    /// that starts after this fails.
    /// </summary>
    public void Dispose()
    {
        var deadline = Stopwatch.StartNew();
        var limit = TimeSpan.FromSeconds(10);
        _threads.Dispose(limit);
        // Taking every permit waits for the plans that hold one.
        var drained = true;
        for (var i = 0; i < 2 * _options.MaxConcurrentDecodes && drained; i++)
            drained = _plans.Wait(Max(limit - deadline.Elapsed, TimeSpan.Zero));
        if (drained)
            _plans.Dispose();
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    /// <summary>
    /// Reads a stored image's dimensions as displayed, and tells an undecodable file from a passing error. A
    /// quarter-turn EXIF orientation swaps the axes, the same way <see cref="Orient"/> does.
    /// </summary>
    /// <param name="storedPath">The stored path of the original.</param>
    /// <param name="cancellationToken">A token that cancels the read.</param>
    /// <returns>The dimensions, or none with the reason.</returns>
    public async Task<ProbeResult> ProbeAsync(string storedPath, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _probeAttempts);
        try
        {
            await using var input = await store.OpenReadAsync(storedPath, cancellationToken);
            using var codec = SKCodec.Create(input);
            if (codec is null || codec.Info.Width == 0 || codec.Info.Height == 0)
                return new ProbeResult(null, Undecodable: true);
            var info = codec.Info;
            return new ProbeResult(IsQuarterTurn(codec.EncodedOrigin) ? (info.Height, info.Width) : (info.Width, info.Height), Undecodable: false);
        }
#pragma warning disable CA1031 // A file that cannot be read has no dimensions. The upload goes on without them.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogProbeFailed(ex, storedPath);
            return new ProbeResult(null, Undecodable: false);
        }
    }

    /// <summary>
    /// Writes WebP renditions of a stored original at each configured width below its displayed width, and
    /// at its displayed width up to <see cref="AppKitContentImagesOptions.MaxWidth"/>. If a width fails, the
    /// renditions already written are deleted again.
    /// </summary>
    /// <param name="storedPath">The stored path of the original.</param>
    /// <param name="cancellationToken">A token that cancels the work.</param>
    /// <param name="only">The widths to write, or <c>null</c> for all of them. Other widths are skipped.</param>
    /// <returns>The renditions, or none with the reason.</returns>
    /// <exception cref="OperationCanceledException">When <paramref name="cancellationToken"/> is canceled. No renditions stay behind.</exception>
    public async Task<VariantResult> GenerateWebpVariantsAsync(string storedPath, CancellationToken cancellationToken, IReadOnlyCollection<int>? only = null)
    {
        var plan = await PlanAsync(storedPath, cancellationToken);
        using var _ = await WaitForDecodeSlotAsync(plan, cancellationToken);
        return await GenerateInSlotAsync(plan, cancellationToken, only);
    }

    /// <summary>
    /// Reads from a stored original's header the size it decodes at and the memory its decode is estimated
    /// to take, before any pixels are decoded. An image over
    /// <see cref="AppKitContentImagesOptions.MaxImageDimension"/> or
    /// <see cref="AppKitContentImagesOptions.MaxImagePixels"/> is refused outright. An image whose decoder
    /// holds it whole in memory, as <see cref="DecodeKind"/> reads from its bytes, is refused when its full
    /// size is over <see cref="AppKitContentImagesOptions.MaxSourceDimension"/> or
    /// <see cref="AppKitContentImagesOptions.MaxSourcePixels"/>. A codec that can scale decodes at the
    /// smallest power-of-two reduction whose displayed width is still at least
    /// <see cref="AppKitContentImagesOptions.MaxWidth"/>. When that bitmap is over those limits, or its
    /// estimate over <see cref="AppKitContentImagesOptions.MaxDecodeBytes"/>, the decode takes the largest
    /// size that fits: a JPEG at one of the scales 1/8 to 7/8, and a WebP at any size. An image that fits
    /// at no size is refused.
    /// </summary>
    /// <returns>The plan. It holds a refusal when the file cannot be decoded or is over a limit, and decodes nothing after a passing error.</returns>
    internal async Task<DecodePlan> PlanAsync(string storedPath, CancellationToken cancellationToken)
    {
        await _plans.WaitAsync(cancellationToken);
        try
        {
            return await ReadPlanAsync(storedPath, cancellationToken);
        }
        finally
        {
            _plans.Release();
        }
    }

    private async Task<DecodePlan> ReadPlanAsync(string storedPath, CancellationToken cancellationToken)
    {
        try
        {
            await using var input = await store.OpenReadAsync(storedPath, cancellationToken);
            using var codec = SKCodec.Create(input);
            if (codec is null)
            {
                LogUndecodable(storedPath);
                return DecodePlan.Refused(storedPath, Unreadable);
            }

            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0)
                return DecodePlan.Refused(storedPath, Unreadable);
            if (info.Width > _options.MaxImageDimension || info.Height > _options.MaxImageDimension)
            {
                LogTooLarge(storedPath, info.Width, info.Height);
                return DecodePlan.Refused(storedPath, string.Create(CultureInfo.InvariantCulture, $"The image exceeds the {_options.MaxImageDimension} pixel limit per side. {MakeSmaller}"));
            }
            if ((long)info.Width * info.Height > _options.MaxImagePixels)
            {
                LogTooLarge(storedPath, info.Width, info.Height);
                return DecodePlan.Refused(storedPath, $"The image exceeds the {DescribePixels(_options.MaxImagePixels)} limit. {MakeSmaller}");
            }
            DecodeInfo kind;
            await using (var raw = await store.OpenReadAsync(storedPath, cancellationToken))
                kind = DecodeKind.Read(raw, codec.EncodedFormat, info.Size, raw.CanSeek ? raw.Length : _options.MaxImageBytes, _options.MaxDecodeBytes, FitsBitmap(info.Size), cancellationToken);
            // A decoder that holds the whole image in memory is bounded by the header size, whatever the scale.
            if (kind.Buffered is not null && !FitsBitmap(info.Size))
            {
                LogTooLarge(storedPath, info.Width, info.Height);
                return DecodePlan.Refused(storedPath, OverBitmapLimits(info.Size, kind.Buffered));
            }

            var origin = codec.EncodedOrigin;
            var quarterTurn = IsQuarterTurn(origin);
            // Only a format that cannot carry alpha takes the cheaper opaque figures. A header flag can lie.
            var opaque = kind.Opaque;
            int DisplayWidth(SKSizeI size) => quarterTurn ? size.Height : size.Width;
            long Cost(SKSizeI size, int cap = int.MaxValue) => EstimateBytes(size, info.Width, origin, kind, opaque, cap);
            bool Fits(SKSizeI size) => FitsBitmap(size) && Cost(size) <= _options.MaxDecodeBytes;

            // The renditions are as wide as the image is displayed, so a quarter turn measures the stored height.
            var displayWidth = DisplayWidth(info.Size);
            var targetWidth = Math.Min(displayWidth, _options.MaxWidth);
            var sample = 1;
            while (displayWidth / (sample * 2) >= targetWidth)
                sample *= 2;
            // The codec rounds the scale to one it supports and answers the full size when it supports none.
            var preferred = sample == 1 ? info.Size : codec.GetScaledDimensions(1f / sample);
            if (DisplayWidth(preferred) < targetWidth)
                preferred = info.Size;
            SKSizeI? chosen = Fits(preferred) ? preferred : Smaller(codec, preferred).Cast<SKSizeI?>().FirstOrDefault(s => Fits(s!.Value));
            if (chosen is { } size)
                return DecodePlan.Ready(storedPath, info.Size, size, origin, Cost(size), int.MaxValue, opaque);

            // No size fits with every rendition, so the widest renditions go. The size that keeps the widest
            // rendition wins, the larger size on a tie.
            var candidates = Smaller(codec, preferred).Prepend(preferred).Where(FitsBitmap).ToList();
            SKSizeI best = default;
            var bestCap = 0;
            foreach (var candidate in candidates)
            {
                var cap = WidestRendition(DisplayWidth(candidate), c => Cost(candidate, c));
                if (cap > bestCap)
                    (best, bestCap) = (candidate, cap);
            }
            // A rendition narrower than the smallest width the options make, or than the image, is no use.
            var floor = Math.Min(DisplayWidth(info.Size), _options.Widths.Where(w => w > 0).DefaultIfEmpty(_options.MaxWidth).Min());
            if (bestCap >= floor)
            {
                LogNarrowed(storedPath, info.Width, info.Height, bestCap);
                return DecodePlan.Ready(storedPath, info.Size, best, origin, Cost(best, bestCap), bestCap, opaque);
            }

            LogTooLarge(storedPath, info.Width, info.Height);
            if (candidates.Count == 0)
                return DecodePlan.Refused(storedPath, OverBitmapLimits(info.Size, FormatName(codec.EncodedFormat)));
            LogOverBudget(storedPath, Cost(candidates[^1], 1), _options.MaxDecodeBytes);
            return DecodePlan.Refused(storedPath, kind.Buffered is null
                ? $"The image is too large to convert. {MakeSmaller}"
                : $"The image is too large to convert as {Article(kind.Buffered)} {kind.Buffered} file. {SaveAsJpeg}");
        }
#pragma warning disable CA1031 // The plan reports the failure. An upload is then refused, and a backfill tries again later.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            LogGenerateFailed(ex, storedPath);
            return DecodePlan.Failure(storedPath);
        }
    }

    // The sizes below the preferred one that the codec decodes at, largest first: the JPEG scales of 1/8 to
    // 7/8, and for WebP each width down to 1 at the height that keeps the aspect ratio. Other codecs decode
    // at their full size only.
    private static IEnumerable<SKSizeI> Smaller(SKCodec codec, SKSizeI preferred)
    {
        var full = codec.Info.Size;
        var sizes = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Jpeg => Enumerable.Range(1, 8).Reverse().Select(n => codec.GetScaledDimensions(n / 8f)),
            SKEncodedImageFormat.Webp => Enumerable.Range(1, preferred.Width - 1).Reverse().Select(w => codec.GetScaledDimensions((float)w / full.Width)),
            _ => [],
        };
        return sizes.Where(s => s.Width < preferred.Width && s.Height <= preferred.Height).Distinct();
    }

    // The widest rendition, at most the displayed width and MaxWidth, whose estimate fits in MaxDecodeBytes,
    // or 0 when even a rendition one pixel wide does not. A rendition at the displayed width encodes the
    // bitmap itself, so it can fit where a narrower one does not, and it is tried first.
    private int WidestRendition(int displayWidth, Func<int, long> cost)
    {
        var full = Math.Min(displayWidth, _options.MaxWidth);
        if (cost(full) <= _options.MaxDecodeBytes)
            return full;
        int low = 0, high = full - 1;
        while (low < high)
        {
            var middle = low + (high - low + 1) / 2;
            if (cost(middle) <= _options.MaxDecodeBytes)
                low = middle;
            else
                high = middle - 1;
        }
        return low;
    }

    /// <summary>
    /// Estimates the memory in bytes that decoding an image at <paramref name="size"/> and writing its
    /// renditions takes at most: the bitmap, plus whichever is larger of the decoder's own memory and the
    /// largest rendition being encoded with the encoded renditions kept so far, plus the bits that track an
    /// orientation in place, row buffers, and a fixed overhead. The decoder is gone before the first rendition
    /// is encoded. The renditions stop at <paramref name="maxRenditionWidth"/>.
    /// </summary>
    internal long EstimateBytes(SKSizeI size, int storedWidth, SKEncodedOrigin origin, DecodeInfo kind, bool opaque, int maxRenditionWidth = int.MaxValue)
    {
        var pixels = (long)size.Width * size.Height;
        var quarterTurn = IsQuarterTurn(origin);
        var (displayWidth, displayHeight) = quarterTurn ? (size.Height, size.Width) : (size.Width, size.Height);
        var (encoderBytes, outputBytes) = EncoderBytesPerPixel(_options.Quality, opaque);
        long encoding = 0, outputs = 0;
        foreach (var width in Widths(displayWidth, maxRenditionWidth))
        {
            long rendition = (long)width * RenditionHeight(displayHeight, displayWidth, width);
            // The widest rendition at the displayed width encodes the bitmap itself. Each other one is a resized copy.
            var copy = width == displayWidth ? 0 : BytesPerPixel * rendition;
            encoding = Math.Max(encoding, copy + encoderBytes * rendition);
            // The encoded renditions are kept until the last one is encoded.
            outputs += outputBytes * rendition;
        }
        encoding += outputs;
        var orientation = quarterTurn ? (pixels + 7) / 8 : 0;
        return DecodeOverhead + RowBytesPerColumn * storedWidth + BytesPerPixel * pixels + Math.Max(kind.WorkingBytes, encoding + orientation);
    }

    // The WebP encoder's memory a pixel, and the encoded file's, both measured on Linux with noise, which
    // takes the most. Opaque noise grows with the quality. Noise with varying alpha takes the most below 96.
    private static (long Encoder, long Output) EncoderBytesPerPixel(int quality, bool opaque) => (opaque, quality) switch
    {
        (true, <= 50) => (15, 1),
        (true, <= 80) => (19, 1),
        (true, <= 90) => (22, 1),
        (true, _) => (25, 3),
        (false, <= 95) => (34, 2),
        (false, _) => (26, 4),
    };

    private static int RenditionHeight(int displayHeight, int displayWidth, int width) =>
        Math.Max(1, (int)Math.Round((double)displayHeight * width / displayWidth));

    /// <summary>The widths of the renditions that <paramref name="plan"/> makes, empty when it decodes nothing.</summary>
    internal IReadOnlyList<int> PlannedWidths(DecodePlan plan) =>
        plan.Decodes ? Widths(IsQuarterTurn(plan.Origin) ? plan.Size.Height : plan.Size.Width, plan.MaxRenditionWidth) : [];

    /// <summary>
    /// Waits for room to run the decode of <paramref name="plan"/>. A plan that decodes nothing does not
    /// wait. Dispose the result to free the room.
    /// </summary>
    internal Task<IDisposable> WaitForDecodeSlotAsync(DecodePlan plan, CancellationToken cancellationToken) =>
        plan.Decodes ? WaitForDecodeSlotAsync(plan.Cost, cancellationToken) : Task.FromResult<IDisposable>(NoRoom.Instance);

    /// <summary>
    /// Waits until <paramref name="bytes"/> fit in <see cref="AppKitContentImagesOptions.MaxTotalDecodeBytes"/>
    /// beside the decodes that run, and fewer than <see cref="AppKitContentImagesOptions.MaxConcurrentDecodes"/>
    /// run. Dispose the result to free the room.
    /// </summary>
    internal async Task<IDisposable> WaitForDecodeSlotAsync(long bytes, CancellationToken cancellationToken) =>
        await _budget.WaitAsync(bytes, cancellationToken);

    /// <summary>Does the work of <see cref="GenerateWebpVariantsAsync"/> in room from <see cref="WaitForDecodeSlotAsync(DecodePlan, CancellationToken)"/>.</summary>
    internal async Task<VariantResult> GenerateInSlotAsync(DecodePlan plan, CancellationToken cancellationToken, IReadOnlyCollection<int>? only = null)
    {
        try
        {
            Interlocked.Increment(ref _decodeAttempts);
            if (!plan.Decodes)
                return new VariantResult([], Undecodable: plan.Refusal is not null, [], plan.Refusal);
            Rendered rendered;
            await using (var input = await store.OpenReadAsync(plan.StoredPath, cancellationToken))
                rendered = await _threads.RunAsync(() => Render(input, plan, only, cancellationToken));
            if (rendered.Refusal is not null)
                return new VariantResult([], Undecodable: true, [], rendered.Refusal);
            return new VariantResult(await SaveAsync(rendered.Encoded, cancellationToken), Undecodable: false, rendered.Widths);
        }
#pragma warning disable CA1031 // The result reports the failure. An upload is then refused, and a backfill tries again later.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            LogGenerateFailed(ex, plan.StoredPath);
            return new VariantResult([], Undecodable: false, []);
        }
    }

    private sealed class NoRoom : IDisposable
    {
        public static readonly NoRoom Instance = new();

        public void Dispose()
        {
        }
    }

    /// <summary>The renditions encoded from an original, or the refusal when it could not be decoded.</summary>
    private sealed record Rendered(IReadOnlyList<int> Widths, List<(int Width, SKData Data)> Encoded, string? Refusal = null);

    /// <summary>
    /// Decodes an original at the size its plan chose, orients it as displayed, and encodes each rendition,
    /// smallest first. It runs on one of the render threads from start to end, so the native memory that the
    /// decoder and the encoder free stays with that thread, where the next rendition and the next decode take
    /// it again. The decoder is closed before the bitmap is oriented in place.
    /// </summary>
    private Rendered Render(Stream input, DecodePlan plan, IReadOnlyCollection<int>? only, CancellationToken cancellationToken)
    {
        SKBitmap? decoded;
        SKEncodedOrigin origin;
        using (var codec = SKCodec.Create(input))
        {
            if (codec is null)
            {
                LogUndecodable(plan.StoredPath);
                return new Rendered([], [], Unreadable);
            }
            // The plan's estimate holds only for the file it read.
            if (codec.Info.Size != plan.FullSize || codec.EncodedOrigin != plan.Origin)
                throw new InvalidOperationException("The image changed after its decode was planned.");
            origin = codec.EncodedOrigin;
            decoded = SKBitmap.Decode(codec, new SKImageInfo(plan.Size.Width, plan.Size.Height, SKImageInfo.PlatformColorType, plan.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul));
        }
        if (decoded is null)
        {
            LogUndecodable(plan.StoredPath);
            return new Rendered([], [], Unreadable);
        }

        // The decoder's memory goes back before the encoder takes its own.
        Trim();
        // SKBitmap.Decode ignores the EXIF orientation, so it is applied here.
        SKBitmap oriented;
        try
        {
            oriented = Orient(decoded, origin);
        }
        catch
        {
            decoded.Dispose();
            throw;
        }
        using var original = oriented;
        // An immutable bitmap shares its pixels with the images drawn and encoded from it instead of copying them.
        original.SetImmutable();
        var widths = Widths(original.Width, plan.MaxRenditionWidth);
        var encoded = new List<(int Width, SKData Data)>();
        try
        {
            foreach (var width in widths.Where(w => only is null || only.Contains(w)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = width == original.Width
                    ? original
                    : original.Resize(new SKImageInfo(width, RenditionHeight(original.Height, original.Width, width), original.ColorType, original.AlphaType), new SKSamplingOptions(SKCubicResampler.Mitchell));
                if (target is null)
                    continue;
                try
                {
                    target.SetImmutable();
                    using var image = SKImage.FromBitmap(target);
                    if (image.Encode(SKEncodedImageFormat.Webp, _options.Quality) is { } data)
                        encoded.Add((width, data));
                }
                finally
                {
                    if (!ReferenceEquals(target, original))
                        target.Dispose();
                    Trim();
                }
            }
        }
        catch
        {
            foreach (var (_, data) in encoded)
                data.Dispose();
            throw;
        }
        return new Rendered(widths, encoded);
    }

    private void Trim()
    {
        if (NativeHeap.Trim() is { } reason)
            LogTrimUnavailable(reason);
    }

    // The article before an encoding's name, such as an animated WebP.
    private static string Article(string encoding) => "aeiou".Contains(encoding[0], StringComparison.Ordinal) ? "an" : "a";

    private bool FitsBitmap(SKSizeI size) =>
        size.Width <= _options.MaxSourceDimension && size.Height <= _options.MaxSourceDimension
        && (long)size.Width * size.Height <= _options.MaxSourcePixels;

    private const string MakeSmaller = "Make it smaller and try again.";
    private const string SaveAsJpeg = "Save it as a standard JPEG, or make it smaller, and try again.";

    private string OverBitmapLimits(SKSizeI size, string encoding) =>
        (long)size.Width * size.Height > _options.MaxSourcePixels
            ? $"The image exceeds the {DescribePixels(_options.MaxSourcePixels)} limit for {encoding} files. {SaveAsJpeg}"
            : string.Create(CultureInfo.InvariantCulture, $"The image exceeds the {_options.MaxSourceDimension} pixel limit per side for {encoding} files. {SaveAsJpeg}");

    private static string DescribePixels(long pixels) =>
        pixels % 1_000_000 == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{pixels / 1_000_000} megapixel")
            : string.Create(CultureInfo.InvariantCulture, $"{pixels} pixel");

    private static string FormatName(SKEncodedImageFormat format) => format switch
    {
        SKEncodedImageFormat.Png => "PNG",
        SKEncodedImageFormat.Gif => "GIF",
        SKEncodedImageFormat.Jpeg => "JPEG",
        SKEncodedImageFormat.Webp => "WebP",
        _ => format.ToString().ToUpperInvariant(),
    };

    // Each configured width below the displayed width, and the displayed width up to MaxWidth, stopping at
    // the widest rendition that fits in the memory limit.
    private List<int> Widths(int displayWidth, int maxRenditionWidth)
    {
        var fullWidth = Math.Min(Math.Min(displayWidth, _options.MaxWidth), maxRenditionWidth);
        return _options.Widths
            .Where(w => w > 0 && w < fullWidth)
            .Append(fullWidth)
            .Distinct()
            .Order()
            .ToList();
    }

    // Saves the encoded renditions and frees each one's memory.
    private async Task<IReadOnlyList<GeneratedVariant>> SaveAsync(List<(int Width, SKData Data)> encoded, CancellationToken cancellationToken)
    {
        var results = new List<GeneratedVariant>();
        try
        {
            foreach (var (width, data) in encoded)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await using var stream = data.AsStream();
                    var stored = await store.SaveAsync(stream, $"{width}.webp", cancellationToken);
                    results.Add(new GeneratedVariant(width, stored.StoredPath, stored.SizeBytes));
                }
                catch (AppKitFileRefusedException ex)
                {
                    // A rendition larger than the upload limit is skipped. The other widths still serve.
                    LogVariantRefused(width, ex.Message);
                }
            }
        }
        catch
        {
            // Nothing records the renditions written so far, so they go too, even after a cancel.
            foreach (var variant in results)
                await store.DeleteAsync(variant.StoredPath, CancellationToken.None);
            throw;
        }
        finally
        {
            foreach (var (_, data) in encoded)
                data.Dispose();
        }

        LogGenerated(results.Count);
        return results;
    }

    private static bool IsQuarterTurn(SKEncodedOrigin origin) =>
        origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

    /// <summary>
    /// Moves a bitmap's pixels to where an EXIF orientation displays them, in its own memory. Returns the
    /// bitmap itself, or for a quarter turn a bitmap with the sides swapped over the same pixels, which owns
    /// <paramref name="bitmap"/> and disposes it. Dispose only the result.
    /// </summary>
    internal static SKBitmap Orient(SKBitmap bitmap, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft || (int)origin is < 1 or > 8)
            return bitmap;
        if (bitmap.BytesPerPixel != BytesPerPixel || bitmap.RowBytes != bitmap.Width * BytesPerPixel)
            throw new ArgumentException("Only a bitmap of four bytes a pixel without row padding is oriented in place.", nameof(bitmap));
        int width = bitmap.Width, height = bitmap.Height;
        var pixels = MemoryMarshal.Cast<byte, uint>(bitmap.GetPixelSpan());
        if (!IsQuarterTurn(origin))
        {
            switch (origin)
            {
                case SKEncodedOrigin.TopRight:
                    FlipRows(pixels, width);
                    break;
                case SKEncodedOrigin.BottomRight:
                    pixels.Reverse();
                    break;
                default:
                    FlipColumns(pixels, width);
                    break;
            }
            return bitmap;
        }

        // A transpose is the turn that LeftTop names. The other quarter turns add a flip of the result.
        Transpose(pixels, width, height);
        switch (origin)
        {
            case SKEncodedOrigin.RightTop:
                FlipRows(pixels, height);
                break;
            case SKEncodedOrigin.RightBottom:
                pixels.Reverse();
                break;
            case SKEncodedOrigin.LeftBottom:
                FlipColumns(pixels, height);
                break;
        }
        var turned = new SKBitmap();
        var info = bitmap.Info.WithSize(height, width);
        if (!turned.InstallPixels(info, bitmap.GetPixels(), info.RowBytes, (_, context) => ((SKBitmap)context!).Dispose(), bitmap))
        {
            turned.Dispose();
            throw new InvalidOperationException("The turned bitmap could not take the pixels.");
        }
        return turned;
    }

    // Mirrors each row, for a bitmap of the given width.
    private static void FlipRows(Span<uint> pixels, int width)
    {
        for (var row = 0; row < pixels.Length; row += width)
            pixels.Slice(row, width).Reverse();
    }

    // Swaps the rows top for bottom, for a bitmap of the given width.
    private static void FlipColumns(Span<uint> pixels, int width)
    {
        var rows = pixels.Length / width;
        var spare = new uint[width];
        for (int top = 0, bottom = rows - 1; top < bottom; top++, bottom--)
        {
            var a = pixels.Slice(top * width, width);
            var b = pixels.Slice(bottom * width, width);
            a.CopyTo(spare);
            b.CopyTo(a);
            spare.CopyTo(b);
        }
    }

    // Transposes a width by height bitmap into a height by width one in its own memory. Each pixel moves along
    // its cycle of the permutation, and one bit a pixel marks the ones already moved.
    private static void Transpose(Span<uint> pixels, int width, int height)
    {
        var last = (long)pixels.Length - 1;
        if (last < 2)
            return;
        var moved = new ulong[(pixels.Length + 63) / 64];
        for (long start = 1; start < last; start++)
        {
            if ((moved[start >> 6] & (1UL << (int)(start & 63))) != 0)
                continue;
            // The pixel at row r and column c, index r * width + c, goes to index c * height + r.
            var carried = pixels[(int)start];
            var index = start;
            do
            {
                var next = index * height % last;
                (pixels[(int)next], carried) = (carried, pixels[(int)next]);
                moved[next >> 6] |= 1UL << (int)(next & 63);
                index = next;
            }
            while (index != start);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the dimensions of {StoredPath}")]
    private partial void LogProbeFailed(Exception ex, string storedPath);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not decode image {StoredPath} for WebP renditions")]
    private partial void LogUndecodable(string storedPath);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Image {StoredPath} ({Width}x{Height}) is over the size limits, so it gets no WebP renditions")]
    private partial void LogTooLarge(string storedPath, int width, int height);

    [LoggerMessage(Level = LogLevel.Information, Message = "Image {StoredPath} ({Width}x{Height}) gets renditions up to {MaxWidth} px wide, the widest that fit in the memory limit")]
    private partial void LogNarrowed(string storedPath, int width, int height, int maxWidth);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Image {StoredPath} needs an estimated {Bytes} bytes to convert, over the {Limit} byte limit")]
    private partial void LogOverBudget(string storedPath, long bytes, long limit);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Native image memory is not trimmed, because the C library is not glibc: {Reason}")]
    private partial void LogTrimUnavailable(string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed writing WebP renditions for {StoredPath}")]
    private partial void LogGenerateFailed(Exception ex, string storedPath);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipped the {Width} px WebP rendition: {Reason}")]
    private partial void LogVariantRefused(int width, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Generated {Count} WebP renditions")]
    private partial void LogGenerated(int count);
}
