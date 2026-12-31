using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SkiaSharp;
using Xunit;

namespace SjolystInnovation.AppKit.Storage.Images.Tests;

/// <summary>The byte-weighted decode budget, the plan read from a header, and the orientation in place.</summary>
public sealed class DecodeBudgetTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"appkit-budget-{Guid.NewGuid():N}");
    private readonly ServiceProvider _provider;
    private readonly List<ImageProcessor> _processors = [];

    public DecodeBudgetTests()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddAppKitFileStore("budget", o => { o.Path = _root; o.Allowed = AppKitFileKinds.Images; o.MaxBytes = 50 * 1024 * 1024; });
        _provider = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        foreach (var processor in _processors)
            processor.Dispose();
        _provider.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private IAppKitFileStore Store => _provider.GetRequiredKeyedService<IAppKitFileStore>("budget");

    [Fact(Timeout = 30_000)]
    public async Task Small_decodes_run_side_by_side_and_one_that_does_not_fit_waits_for_room()
    {
        var budget = new DecodeBudget(100, 3);
        using var first = await budget.WaitAsync(40, CancellationToken.None).WaitAsync(Deadline);
        var second = await budget.WaitAsync(40, CancellationToken.None).WaitAsync(Deadline);

        var third = budget.WaitAsync(30, CancellationToken.None);

        Assert.False(third.IsCompleted);
        Assert.Equal(80, budget.Bytes);
        second.Dispose();
        using var admitted = await third.WaitAsync(Deadline);
        Assert.Equal(70, budget.Bytes);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_small_decode_waits_behind_a_large_one_that_came_first()
    {
        var budget = new DecodeBudget(100, 3);
        var held = await budget.WaitAsync(60, CancellationToken.None).WaitAsync(Deadline);
        var large = budget.WaitAsync(50, CancellationToken.None);

        var small = budget.WaitAsync(10, CancellationToken.None);

        Assert.False(small.IsCompleted);
        held.Dispose();
        using var a = await large.WaitAsync(Deadline);
        using var b = await small.WaitAsync(Deadline);
        Assert.Equal(60, budget.Bytes);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_canceled_wait_at_the_front_lets_the_next_one_in()
    {
        var budget = new DecodeBudget(100, 3);
        using var held = await budget.WaitAsync(60, CancellationToken.None).WaitAsync(Deadline);
        using var abort = new CancellationTokenSource();
        var large = budget.WaitAsync(50, abort.Token);
        var small = budget.WaitAsync(10, CancellationToken.None);

        await abort.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => large.WaitAsync(Deadline));
        using var admitted = await small.WaitAsync(Deadline);
        Assert.Equal(70, budget.Bytes);
        Assert.Equal(0, budget.Waiting);
    }

    [Fact(Timeout = 30_000)]
    public async Task The_count_limit_holds_however_little_the_decodes_take()
    {
        var budget = new DecodeBudget(100, 1);
        var held = await budget.WaitAsync(1, CancellationToken.None).WaitAsync(Deadline);

        var next = budget.WaitAsync(1, CancellationToken.None);

        Assert.False(next.IsCompleted);
        held.Dispose();
        using var admitted = await next.WaitAsync(Deadline);
    }

    private async Task<(ImageProcessor Processor, string StoredPath)> StoreAsync(byte[] file, string name, AppKitContentImagesOptions? options = null)
    {
        var stored = await Store.SaveAsync(new MemoryStream(file), name);
        var processor = new ImageProcessor(Options.Create(options ?? new AppKitContentImagesOptions()), Store, NullLogger<ImageProcessor>.Instance);
        _processors.Add(processor);
        return (processor, stored.StoredPath);
    }

    private async Task<byte[]> ReadAsync(string storedPath)
    {
        await using var stream = await Store.OpenReadAsync(storedPath);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    private static readonly AppKitContentImagesOptions Roomy = new() { MaxDecodeBytes = 4L << 30, MaxTotalDecodeBytes = 4L << 30 };

    [Fact(Timeout = 60_000)]
    public async Task A_jpeg_over_the_side_limit_decodes_at_an_eighth_scale_and_keeps_the_widest_rendition()
    {
        // At half size it would be 1500 wide. Six eighths keeps it 2250 wide and 7500 high.
        var (processor, path) = await StoreAsync(TestImages.Jpeg(3000, 10_000), "tall.jpg", Roomy);

        var plan = await processor.PlanAsync(path, CancellationToken.None);
        var result = await processor.GenerateWebpVariantsAsync(path, CancellationToken.None);

        Assert.Equal(new SKSizeI(2250, 7500), plan.Size);
        Assert.Equal(2000, result.Variants[^1].Width);
    }

    [Fact(Timeout = 60_000)]
    public async Task A_lossy_webp_over_the_side_limit_decodes_at_the_largest_size_that_fits()
    {
        var (processor, path) = await StoreAsync(TestImages.Webp(3000, 10_000), "tall.webp", Roomy);

        var plan = await processor.PlanAsync(path, CancellationToken.None);

        Assert.Equal(new SKSizeI(2400, 8000), plan.Size);
    }

    [Fact(Timeout = 60_000)]
    public async Task A_jpeg_whose_renditions_are_over_the_memory_limit_decodes_smaller_with_narrower_renditions()
    {
        // The default 224 MiB holds a 2000 px rendition of a 3 by 4 photo, but not of this 1 by 3 one.
        var (processor, path) = await StoreAsync(TestImages.Jpeg(3000, 9000), "tall.jpg");

        var plan = await processor.PlanAsync(path, CancellationToken.None);

        Assert.True(plan.Decodes);
        Assert.True(plan.Cost <= new AppKitContentImagesOptions().MaxDecodeBytes, $"The estimate is {plan.Cost} bytes.");
        Assert.True(plan.Size.Width < 2000, $"The decode is {plan.Size}.");
    }

    [Fact(Timeout = 60_000)]
    public async Task A_transparent_png_is_estimated_for_the_encoder_memory_that_alpha_takes()
    {
        var (processor, transparent) = await StoreAsync(TestImages.NoisyAlphaPng(1000, 1000), "alpha.png");
        var (_, opaque) = await StoreAsync(TestImages.NoisyOpaquePng(1000, 1000), "opaque.png");

        var withAlpha = await processor.PlanAsync(transparent, CancellationToken.None);
        var without = await processor.PlanAsync(opaque, CancellationToken.None);

        // Measured with noise at quality 80: 34 bytes a pixel with varying alpha, 19 without.
        Assert.True(withAlpha.Cost - without.Cost > 10 * 1000 * 1000, $"{withAlpha.Cost} against {without.Cost} bytes.");
    }

    [Fact(Timeout = 60_000)]
    public async Task A_tall_png_over_the_memory_limit_gets_narrower_renditions_instead_of_a_refusal()
    {
        var (processor, path) = await StoreAsync(TestImages.Png(1170, 7000), "long.png");

        var plan = await processor.PlanAsync(path, CancellationToken.None);
        var result = await processor.GenerateWebpVariantsAsync(path, CancellationToken.None);

        Assert.True(plan.Decodes);
        Assert.InRange(plan.MaxRenditionWidth, 640, 1169);
        Assert.True(plan.Cost <= new AppKitContentImagesOptions().MaxDecodeBytes, $"The estimate is {plan.Cost} bytes.");
        // The cap is the widest that fits: one pixel more is over the limit.
        var png = TestImages.Png(1170, 7000);
        var kind = DecodeKind.Read(new MemoryStream(png), SKEncodedImageFormat.Png, new SKSizeI(1170, 7000), png.Length);
        Assert.True(processor.EstimateBytes(plan.Size, 1170, SKEncodedOrigin.TopLeft, kind, opaque: false, plan.MaxRenditionWidth + 1) > new AppKitContentImagesOptions().MaxDecodeBytes);
        Assert.Equal(plan.MaxRenditionWidth, result.Variants[^1].Width);
        Assert.Equal(plan.MaxRenditionWidth, result.Widths[^1]);
    }

    [Fact(Timeout = 60_000)]
    public async Task An_image_whose_widest_fitting_rendition_is_narrower_than_the_smallest_width_is_refused()
    {
        // At 48 MiB the bitmap and overhead of a 1000 by 4000 PNG leave room for a rendition a few pixels wide.
        var (processor, path) = await StoreAsync(TestImages.Png(1000, 4000), "long.png",
            new AppKitContentImagesOptions { MaxDecodeBytes = 48 << 20, MaxTotalDecodeBytes = 48 << 20 });

        var result = await processor.GenerateWebpVariantsAsync(path, CancellationToken.None);

        Assert.True(result.Undecodable);
        Assert.Equal("The image is too large to convert as a PNG file. Save it as a standard JPEG, or make it smaller, and try again.", result.Refusal);
    }

    [Theory(Timeout = 60_000)]
    [InlineData("png", "The image is too large to convert as a PNG file. Save it as a standard JPEG, or make it smaller, and try again.")]
    [InlineData("progressive", "The image is too large to convert as a progressive JPEG file. Save it as a standard JPEG, or make it smaller, and try again.")]
    public async Task An_image_whose_decoder_takes_more_than_the_memory_limit_is_refused(string kind, string expected)
    {
        // Both decoders keep 32 MB, whatever the scale, beside the 32 MiB every decode is counted for.
        var file = kind == "png" ? TestImages.InterlacedPng16(2000, 2000) : TestImages.ProgressiveJpeg(2000, 2000, components: 4);
        var (processor, path) = await StoreAsync(file, $"a.{kind}", new AppKitContentImagesOptions { MaxDecodeBytes = 40 << 20, MaxTotalDecodeBytes = 40 << 20 });

        var result = await processor.GenerateWebpVariantsAsync(path, CancellationToken.None);

        Assert.True(result.Undecodable);
        Assert.Equal(expected, result.Refusal);
    }

    [Fact(Timeout = 60_000)]
    public async Task A_streamed_jpeg_over_the_memory_limit_at_every_scale_is_refused()
    {
        var (processor, path) = await StoreAsync(TestImages.Jpeg(1600, 1200), "a.jpg", new AppKitContentImagesOptions { MaxDecodeBytes = 16 << 20, MaxTotalDecodeBytes = 16 << 20 });

        var result = await processor.GenerateWebpVariantsAsync(path, CancellationToken.None);

        Assert.True(result.Undecodable);
        Assert.Equal("The image is too large to convert. Make it smaller and try again.", result.Refusal);
    }

    [Fact(Timeout = 60_000)]
    public async Task A_truncated_baseline_jpeg_is_refused_as_nonstandard_over_the_pixel_cap()
    {
        var jpeg = TestImages.Jpeg(1000, 1000);
        var (processor, path) = await StoreAsync(jpeg[..^2], "cut.jpg", new AppKitContentImagesOptions { MaxSourcePixels = 999_999 });

        var result = await processor.GenerateWebpVariantsAsync(path, CancellationToken.None);

        Assert.Equal("The image exceeds the 999999 pixel limit for nonstandard JPEG files. Save it as a standard JPEG, or make it smaller, and try again.", result.Refusal);
    }

    [Theory]
    [InlineData(16384, 1, 1, "MaxSourceDimension must be at most 16383, the WebP limit.")]
    [InlineData(8000, 2, 1, "MaxDecodeBytes must be at most MaxTotalDecodeBytes.")]
    [InlineData(8000, 40 << 20, 1L << 30, "MaxDecodeBytes must be at least 48 MiB.")]
    public void Options_the_converter_cannot_keep_stop_the_app_from_starting(int maxSourceDimension, long maxDecodeBytes, long maxTotalDecodeBytes, string expected)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddAppKitContentImages<TestDbContext>(o =>
            (o.MaxSourceDimension, o.MaxDecodeBytes, o.MaxTotalDecodeBytes) = (maxSourceDimension, maxDecodeBytes, maxTotalDecodeBytes));
        using var provider = services.BuildServiceProvider();

        var failure = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<AppKitContentImagesOptions>>().Value);

        Assert.Contains(expected, failure.Failures);
    }

    // The orientation drawn into a full-size copy through a matrix, with nearest sampling.
    private static SKBitmap DrawnOrient(SKBitmap bitmap, SKEncodedOrigin origin)
    {
        float w = bitmap.Width, h = bitmap.Height;
        var matrix = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => SKMatrix.Identity,
        };
        var quarterTurn = (int)origin >= (int)SKEncodedOrigin.LeftTop;
        var oriented = quarterTurn
            ? new SKBitmap(bitmap.Height, bitmap.Width, bitmap.ColorType, bitmap.AlphaType)
            : new SKBitmap(bitmap.Width, bitmap.Height, bitmap.ColorType, bitmap.AlphaType);
        using var canvas = new SKCanvas(oriented);
        using var source = SKImage.FromBitmap(bitmap);
        canvas.SetMatrix(matrix);
        canvas.DrawImage(source, 0, 0, SKSamplingOptions.Default);
        return oriented;
    }

    private static SKBitmap Noise(int width, int height, bool opaque)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKImageInfo.PlatformColorType, SKAlphaType.Premul));
        var random = new Random(width * 31 + height);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var alpha = opaque ? (byte)255 : (byte)random.Next(256);
                bitmap.SetPixel(x, y, new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), alpha));
            }
        }
        return bitmap;
    }

    [Theory]
    [InlineData(SKEncodedOrigin.TopRight)]
    [InlineData(SKEncodedOrigin.BottomRight)]
    [InlineData(SKEncodedOrigin.BottomLeft)]
    [InlineData(SKEncodedOrigin.LeftTop)]
    [InlineData(SKEncodedOrigin.RightTop)]
    [InlineData(SKEncodedOrigin.RightBottom)]
    [InlineData(SKEncodedOrigin.LeftBottom)]
    public void Orienting_in_place_gives_the_same_pixels_as_drawing_a_copy(SKEncodedOrigin origin)
    {
        foreach (var (width, height, opaque) in new[] { (173, 97, true), (173, 97, false), (1, 9, true), (9, 1, true) })
        {
            using var source = Noise(width, height, opaque);
            using var expected = DrawnOrient(source, origin);

            using var oriented = ImageProcessor.Orient(Noise(width, height, opaque), origin);

            Assert.Equal((expected.Width, expected.Height), (oriented.Width, oriented.Height));
            Assert.True(expected.GetPixelSpan().SequenceEqual(oriented.GetPixelSpan()), $"The pixels differ for {origin} at {width} by {height}, opaque {opaque}.");
        }
    }

    [Theory(Timeout = 60_000)]
    [InlineData(SKEncodedOrigin.BottomRight)]
    [InlineData(SKEncodedOrigin.RightTop)]
    [InlineData(SKEncodedOrigin.LeftBottom)]
    public async Task Every_rendition_of_a_rotated_jpeg_is_the_same_file_as_orienting_a_full_copy_first(SKEncodedOrigin origin)
    {
        using var photo = Noise(1733, 977, opaque: true);
        var jpeg = TestImages.InsertExifOrientation(TestImages.Encode(photo, SKEncodedImageFormat.Jpeg), origin);
        var (processor, path) = await StoreAsync(jpeg, "rotated.jpg");
        var options = new AppKitContentImagesOptions();

        var renditions = (await processor.GenerateWebpVariantsAsync(path, CancellationToken.None)).Variants;

        using var decoded = SKBitmap.Decode(jpeg);
        using var oriented = DrawnOrient(decoded, origin);
        var widths = options.Widths.Where(w => w < oriented.Width).Append(oriented.Width).Order().ToList();
        Assert.Equal(widths, renditions.Select(r => r.Width));
        foreach (var rendition in renditions)
        {
            using var target = rendition.Width == oriented.Width
                ? oriented.Copy()
                : oriented.Resize(new SKImageInfo(rendition.Width, Math.Max(1, (int)Math.Round((double)oriented.Height * rendition.Width / oriented.Width))), new SKSamplingOptions(SKCubicResampler.Mitchell));
            using var image = SKImage.FromBitmap(target);
            using var expected = image.Encode(SKEncodedImageFormat.Webp, options.Quality);
            Assert.Equal(expected.ToArray(), await ReadAsync(rendition.StoredPath));
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task Renditions_are_encoded_at_the_configured_quality()
    {
        using var photo = Noise(300, 200, opaque: true);
        var (processor, path) = await StoreAsync(TestImages.Encode(photo, SKEncodedImageFormat.Png), "photo.png", new AppKitContentImagesOptions { Quality = 30 });

        var rendition = Assert.Single((await processor.GenerateWebpVariantsAsync(path, CancellationToken.None)).Variants);

        using var image = SKImage.FromBitmap(photo);
        using var atQuality = image.Encode(SKEncodedImageFormat.Webp, 30);
        using var atDefault = image.Encode(SKEncodedImageFormat.Webp, 80);
        var stored = await ReadAsync(rendition.StoredPath);
        Assert.Equal(atQuality.ToArray(), stored);
        Assert.NotEqual(atDefault.ToArray(), stored);
    }
}
