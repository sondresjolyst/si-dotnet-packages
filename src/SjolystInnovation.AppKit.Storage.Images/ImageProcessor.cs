using System.Globalization;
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

    private readonly AppKitContentImagesOptions _options = options.Value;
    // A decode can take hundreds of megabytes, so only a few run at once.
    private readonly SemaphoreSlim _decodes = new(options.Value.MaxConcurrentDecodes, options.Value.MaxConcurrentDecodes);
    private int _decodeAttempts;
    private int _probeAttempts;
    private int _decodeWaiters;

    /// <summary>The number of requests waiting for a decode slot.</summary>
    internal int DecodeWaiters => Volatile.Read(ref _decodeWaiters);

    /// <summary>The number of times <see cref="GenerateWebpVariantsAsync"/> opened a file to decode it.</summary>
    internal int DecodeAttempts => Volatile.Read(ref _decodeAttempts);

    /// <summary>The number of times <see cref="ProbeAsync"/> opened a file.</summary>
    internal int ProbeAttempts => Volatile.Read(ref _probeAttempts);

    public void Dispose() => _decodes.Dispose();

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
        using var _ = await WaitForDecodeSlotAsync(cancellationToken);
        return await GenerateInSlotAsync(storedPath, cancellationToken, only);
    }

    /// <summary>Waits for one of the <see cref="AppKitContentImagesOptions.MaxConcurrentDecodes"/> decode slots. Dispose the result to free it.</summary>
    internal async Task<IDisposable> WaitForDecodeSlotAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _decodeWaiters);
        try
        {
            await _decodes.WaitAsync(cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _decodeWaiters);
        }
        return new Slot(_decodes);
    }

    /// <summary>Does the work of <see cref="GenerateWebpVariantsAsync"/> in a slot from <see cref="WaitForDecodeSlotAsync"/>.</summary>
    internal async Task<VariantResult> GenerateInSlotAsync(string storedPath, CancellationToken cancellationToken, IReadOnlyCollection<int>? only = null)
    {
        try
        {
            Interlocked.Increment(ref _decodeAttempts);
            var (original, refusal) = await DecodeAsync(storedPath, cancellationToken);
            if (original is null)
                return new VariantResult([], Undecodable: true, [], refusal);
            using var _ = original;
            var widths = Widths(original.Width);
            return new VariantResult(await EncodeWidthsAsync(original, widths.Where(w => only is null || only.Contains(w)), cancellationToken), Undecodable: false, widths);
        }
#pragma warning disable CA1031 // The result reports the failure. An upload is then refused, and a backfill tries again later.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            LogGenerateFailed(ex, storedPath);
            return new VariantResult([], Undecodable: false, []);
        }
    }

    private sealed class Slot(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                semaphore.Release();
        }
    }

    /// <summary>
    /// Decodes a stored original, oriented as displayed. The size comes from the header before any pixels
    /// are decoded, and an image over <see cref="AppKitContentImagesOptions.MaxImageDimension"/> or
    /// <see cref="AppKitContentImagesOptions.MaxImagePixels"/> is refused outright. An image whose decoder
    /// holds it whole in memory, as <see cref="DecodeKind"/> reads from its bytes, is refused when its full
    /// size is over <see cref="AppKitContentImagesOptions.MaxSourceDimension"/> or
    /// <see cref="AppKitContentImagesOptions.MaxSourcePixels"/>. A codec that can scale decodes at the
    /// smallest power-of-two reduction whose displayed width is still at least
    /// <see cref="AppKitContentImagesOptions.MaxWidth"/>, and smaller still when that bitmap is over those
    /// limits. No bitmap over those limits is allocated.
    /// </summary>
    /// <returns>The bitmap, or <c>null</c> with the refusal when the file cannot be decoded or is over a size limit.</returns>
    private async Task<(SKBitmap? Bitmap, string? Refusal)> DecodeAsync(string storedPath, CancellationToken cancellationToken)
    {
        await using var input = await store.OpenReadAsync(storedPath, cancellationToken);
        using var codec = SKCodec.Create(input);
        if (codec is null)
        {
            LogUndecodable(storedPath);
            return (null, Unreadable);
        }

        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0)
            return (null, Unreadable);
        if (info.Width > _options.MaxImageDimension || info.Height > _options.MaxImageDimension)
        {
            LogTooLarge(storedPath, info.Width, info.Height);
            return (null, string.Create(CultureInfo.InvariantCulture, $"The image exceeds the {_options.MaxImageDimension} pixel limit per side."));
        }
        if ((long)info.Width * info.Height > _options.MaxImagePixels)
        {
            LogTooLarge(storedPath, info.Width, info.Height);
            return (null, $"The image exceeds the {DescribePixels(_options.MaxImagePixels)} limit.");
        }
        // A decoder that holds the whole image in memory is bounded by the header size, whatever the scale.
        string? buffered;
        await using (var raw = await store.OpenReadAsync(storedPath, cancellationToken))
            buffered = DecodeKind.Buffered(raw, codec.EncodedFormat);
        if (buffered is not null && !FitsBitmap(info.Size))
        {
            LogTooLarge(storedPath, info.Width, info.Height);
            return (null, OverBitmapLimits(info.Size, buffered));
        }

        // The renditions are as wide as the image is displayed, so a quarter turn measures the stored height.
        var quarterTurn = IsQuarterTurn(codec.EncodedOrigin);
        int DisplayWidth(SKSizeI size) => quarterTurn ? size.Height : size.Width;
        var displayWidth = DisplayWidth(info.Size);
        var targetWidth = Math.Min(displayWidth, _options.MaxWidth);
        var sample = 1;
        while (displayWidth / (sample * 2) >= targetWidth)
            sample *= 2;
        // The codec rounds the scale to one it supports and answers the full size when it supports none.
        var size = sample == 1 ? info.Size : codec.GetScaledDimensions(1f / sample);
        if (DisplayWidth(size) < targetWidth)
            size = info.Size;
        // A bitmap over the limits is decoded smaller, as far as the codec scales.
        while (!FitsBitmap(size))
        {
            sample *= 2;
            var smaller = codec.GetScaledDimensions(1f / sample);
            if (smaller.Width >= size.Width && smaller.Height >= size.Height)
                break;
            size = smaller;
        }
        if (!FitsBitmap(size))
        {
            LogTooLarge(storedPath, info.Width, info.Height);
            return (null, OverBitmapLimits(info.Size, FormatName(codec.EncodedFormat)));
        }

        var decodeInfo = new SKImageInfo(size.Width, size.Height, SKImageInfo.PlatformColorType, SKAlphaType.Premul);
        var decoded = SKBitmap.Decode(codec, decodeInfo);
        if (decoded is null && size != info.Size && FitsBitmap(info.Size))
            decoded = SKBitmap.Decode(codec, decodeInfo.WithSize(info.Width, info.Height));
        if (decoded is null)
        {
            LogUndecodable(storedPath);
            return (null, Unreadable);
        }

        // SKBitmap.Decode ignores the EXIF orientation, so it is applied here.
        var oriented = Orient(decoded, codec.EncodedOrigin);
        if (!ReferenceEquals(oriented, decoded))
            decoded.Dispose();
        return (oriented, null);
    }

    private bool FitsBitmap(SKSizeI size) =>
        size.Width <= _options.MaxSourceDimension && size.Height <= _options.MaxSourceDimension
        && (long)size.Width * size.Height <= _options.MaxSourcePixels;

    private string OverBitmapLimits(SKSizeI size, string encoding) =>
        (long)size.Width * size.Height > _options.MaxSourcePixels
            ? $"The image exceeds the {DescribePixels(_options.MaxSourcePixels)} limit for {encoding} files."
            : string.Create(CultureInfo.InvariantCulture, $"The image exceeds the {_options.MaxSourceDimension} pixel limit per side for {encoding} files.");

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

    // Each configured width below the displayed width, and the displayed width up to MaxWidth.
    private List<int> Widths(int displayWidth)
    {
        var fullWidth = Math.Min(displayWidth, _options.MaxWidth);
        return _options.Widths
            .Where(w => w > 0 && w < fullWidth)
            .Append(fullWidth)
            .Distinct()
            .Order()
            .ToList();
    }

    private async Task<IReadOnlyList<GeneratedVariant>> EncodeWidthsAsync(SKBitmap original, IEnumerable<int> widths, CancellationToken cancellationToken)
    {
        var results = new List<GeneratedVariant>();
        try
        {
            foreach (var width in widths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var height = Math.Max(1, (int)Math.Round((double)original.Height * width / original.Width));
                var target = width == original.Width
                    ? original
                    : original.Resize(new SKImageInfo(width, height), new SKSamplingOptions(SKCubicResampler.Mitchell));
                if (target is null)
                    continue;
                try
                {
                    using var image = SKImage.FromBitmap(target);
                    using var data = image.Encode(SKEncodedImageFormat.Webp, _options.Quality);
                    if (data is null)
                        continue;
                    await using var stream = new MemoryStream(data.ToArray(), writable: false);
                    var stored = await store.SaveAsync(stream, $"{width}.webp", cancellationToken);
                    results.Add(new GeneratedVariant(width, stored.StoredPath, stored.SizeBytes));
                }
                catch (AppKitFileRefusedException ex)
                {
                    // A rendition larger than the upload limit is skipped. The other widths still serve.
                    LogVariantRefused(width, ex.Message);
                }
                finally
                {
                    if (!ReferenceEquals(target, original))
                        target.Dispose();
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

        LogGenerated(results.Count);
        return results;
    }

    private static bool IsQuarterTurn(SKEncodedOrigin origin) =>
        origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

    /// <summary>
    /// Draws a bitmap as an EXIF orientation says it is displayed, for all eight orientations with one
    /// matrix. Returns the bitmap itself for <see cref="SKEncodedOrigin.TopLeft"/>.
    /// </summary>
    internal static SKBitmap Orient(SKBitmap bitmap, SKEncodedOrigin origin)
    {
        float w = bitmap.Width, h = bitmap.Height;
        // Each matrix maps a stored pixel (x, y) to where it is displayed: x' = a*x + b*y + c, y' = d*x + e*y + f.
        SKMatrix? matrix = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => null,
        };
        if (matrix is null)
            return bitmap;

        var oriented = IsQuarterTurn(origin)
            ? new SKBitmap(bitmap.Height, bitmap.Width, bitmap.ColorType, bitmap.AlphaType)
            : new SKBitmap(bitmap.Width, bitmap.Height, bitmap.ColorType, bitmap.AlphaType);
        using var canvas = new SKCanvas(oriented);
        using var source = SKImage.FromBitmap(bitmap);
        canvas.SetMatrix(matrix.Value);
        canvas.DrawImage(source, 0, 0, SKSamplingOptions.Default);
        return oriented;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the dimensions of {StoredPath}")]
    private partial void LogProbeFailed(Exception ex, string storedPath);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not decode image {StoredPath} for WebP renditions")]
    private partial void LogUndecodable(string storedPath);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Image {StoredPath} ({Width}x{Height}) is over the size limits, so it gets no WebP renditions")]
    private partial void LogTooLarge(string storedPath, int width, int height);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed writing WebP renditions for {StoredPath}")]
    private partial void LogGenerateFailed(Exception ex, string storedPath);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipped the {Width} px WebP rendition: {Reason}")]
    private partial void LogVariantRefused(int width, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Generated {Count} WebP renditions")]
    private partial void LogGenerated(int count);
}
