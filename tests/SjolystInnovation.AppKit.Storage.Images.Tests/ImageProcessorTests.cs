using SkiaSharp;
using Xunit;

namespace SjolystInnovation.AppKit.Storage.Images.Tests;

/// <summary>Runs the real SkiaSharp decoder and encoder.</summary>
public class ImageProcessorTests
{
    private static async Task<string> SaveAsync(TestApp app, byte[] bytes, string name = "photo") =>
        (await app.Store.SaveAsync(new MemoryStream(bytes), name)).StoredPath;

    private static async Task<byte[]> ReadAsync(TestApp app, string storedPath)
    {
        await using var stream = await app.Store.OpenReadAsync(storedPath);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    [Fact]
    public async Task Probe_reads_the_stored_dimensions_of_a_png_and_a_jpeg()
    {
        await using var app = await TestApp.StartAsync();

        Assert.Equal((1600, 900), (await app.Processor.ProbeAsync(await SaveAsync(app, TestImages.Png(1600, 900)))).Dimensions);
        Assert.Equal((900, 1600), (await app.Processor.ProbeAsync(await SaveAsync(app, TestImages.Png(900, 1600)))).Dimensions);
        Assert.Equal((640, 480), (await app.Processor.ProbeAsync(await SaveAsync(app, TestImages.Jpeg(640, 480)))).Dimensions);
    }

    [Fact]
    public async Task Probe_answers_nothing_for_a_broken_or_missing_file()
    {
        await using var app = await TestApp.StartAsync();

        Assert.Null((await app.Processor.ProbeAsync(await SaveAsync(app, TestImages.BrokenPng()))).Dimensions);
        Assert.Null((await app.Processor.ProbeAsync("does-not-exist.png")).Dimensions);
    }

    [Theory]
    [InlineData(SKEncodedOrigin.TopLeft, 'L', 'R')]
    [InlineData(SKEncodedOrigin.TopRight, 'R', 'L')]
    [InlineData(SKEncodedOrigin.BottomRight, 'B', 'b')]
    [InlineData(SKEncodedOrigin.BottomLeft, 'b', 'B')]
    [InlineData(SKEncodedOrigin.LeftTop, 'L', 'b')]
    [InlineData(SKEncodedOrigin.RightTop, 'R', 'B')]
    [InlineData(SKEncodedOrigin.RightBottom, 'B', 'R')]
    [InlineData(SKEncodedOrigin.LeftBottom, 'b', 'L')]
    public async Task A_jpeg_with_an_exif_orientation_gets_renditions_as_displayed_and_matching_dimensions(SKEncodedOrigin origin, char redCorner, char greenCorner)
    {
        await using var app = await TestApp.StartAsync();
        var stored = await SaveAsync(app, TestImages.Jpeg(800, 400, origin));

        var probed = (await app.Processor.ProbeAsync(stored)).Dimensions;
        var variants = (await app.Processor.GenerateWebpVariantsAsync(stored, CancellationToken.None)).Variants;

        var quarterTurn = (int)origin >= (int)SKEncodedOrigin.LeftTop;
        Assert.Equal(quarterTurn ? (400, 800) : (800, 400), probed);
        var largest = await ReadAsync(app, variants[^1].StoredPath);
        Assert.Equal(probed, TestImages.SizeOf(largest));
        var quarters = TestImages.Quarters(largest);
        Assert.True(TestImages.Near(TestImages.TopLeft, Pick(quarters, redCorner)), $"red is not at {redCorner}");
        Assert.True(TestImages.Near(TestImages.TopRight, Pick(quarters, greenCorner)), $"green is not at {greenCorner}");
    }

    private static SKColor Pick((SKColor TopLeft, SKColor TopRight, SKColor BottomLeft, SKColor BottomRight) q, char corner) => corner switch
    {
        'L' => q.TopLeft,
        'R' => q.TopRight,
        'B' => q.BottomRight,
        _ => q.BottomLeft,
    };

    [Fact]
    public async Task A_png_gets_a_webp_rendition_at_each_width_below_its_own_and_at_its_own()
    {
        await using var app = await TestApp.StartAsync();
        var stored = await SaveAsync(app, TestImages.Png(1600, 900));

        var variants = (await app.Processor.GenerateWebpVariantsAsync(stored, CancellationToken.None)).Variants;

        Assert.Equal([384, 640, 768, 1024, 1366, 1600], variants.Select(v => v.Width));
        foreach (var variant in variants)
        {
            var bytes = await ReadAsync(app, variant.StoredPath);
            Assert.Equal("RIFF"u8.ToArray(), bytes[..4]);
            Assert.Equal(variant.SizeBytes, bytes.Length);
            Assert.EndsWith(".webp", variant.StoredPath, StringComparison.Ordinal);
            Assert.Equal((variant.Width, (int)Math.Round(900.0 * variant.Width / 1600)), TestImages.SizeOf(bytes));
        }
    }

    [Fact]
    public async Task A_large_png_decodes_at_full_size_and_is_resized_to_the_widest_rendition()
    {
        await using var app = await TestApp.StartAsync();
        var stored = await SaveAsync(app, TestImages.Png(4100, 3000));

        var variants = (await app.Processor.GenerateWebpVariantsAsync(stored, CancellationToken.None)).Variants;

        Assert.Equal([384, 640, 768, 1024, 1366, 1600, 2000], variants.Select(v => v.Width));
        Assert.Equal((2000, 1463), TestImages.SizeOf(await ReadAsync(app, variants[^1].StoredPath)));
    }

    [Fact]
    public async Task A_large_jpeg_decodes_downscaled_and_still_reaches_the_widest_rendition()
    {
        await using var app = await TestApp.StartAsync();
        var stored = await SaveAsync(app, TestImages.Jpeg(4000, 3000));

        var variants = (await app.Processor.GenerateWebpVariantsAsync(stored, CancellationToken.None)).Variants;

        Assert.Equal(2000, variants[^1].Width);
        Assert.Equal((2000, 1500), TestImages.SizeOf(await ReadAsync(app, variants[^1].StoredPath)));
    }

    [Fact]
    public async Task A_broken_file_gets_no_renditions()
    {
        await using var app = await TestApp.StartAsync();
        var stored = await SaveAsync(app, TestImages.BrokenPng());

        Assert.Empty((await app.Processor.GenerateWebpVariantsAsync(stored, CancellationToken.None)).Variants);
        Assert.Single(app.Files());
    }

    [Fact]
    public async Task An_image_over_the_side_limit_gets_no_renditions_and_the_side_limit_as_its_refusal()
    {
        await using var app = await TestApp.StartAsync(storage: new() { ["Storage:MaxSourceDimension"] = "1000" });
        var stored = await SaveAsync(app, TestImages.Png(1200, 300));

        var result = await app.Processor.GenerateWebpVariantsAsync(stored, CancellationToken.None);

        Assert.Empty(result.Variants);
        Assert.True(result.Undecodable);
        Assert.Equal("The image exceeds the 1000 pixel limit per side for PNG files. Save it as a standard JPEG, or make it smaller, and try again.", result.Refusal);
    }

    [Fact]
    public async Task Configured_widths_replace_the_defaults_and_max_width_caps_the_widest()
    {
        await using var app = await TestApp.StartAsync(storage: new()
        {
            ["Storage:Widths:0"] = "100",
            ["Storage:Widths:1"] = "200",
            ["Storage:MaxWidth"] = "1000",
        });
        var stored = await SaveAsync(app, TestImages.Png(1200, 400));

        var variants = (await app.Processor.GenerateWebpVariantsAsync(stored, CancellationToken.None)).Variants;

        Assert.Equal([100, 200, 1000], variants.Select(v => v.Width));
    }
}
