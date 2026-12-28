using SkiaSharp;
using Xunit;

namespace SjolystInnovation.AppKit.Storage.Images.Tests;

public class DecodeKindTests
{
    private static string? Buffered(byte[] file)
    {
        using var codec = SKCodec.Create(new MemoryStream(file));
        return DecodeKind.Buffered(new MemoryStream(file), codec.EncodedFormat);
    }

    [Fact]
    public void A_baseline_jpeg_with_an_exif_thumbnail_decodes_in_rows() =>
        Assert.Null(Buffered(TestImages.WithThumbnail(TestImages.Jpeg(800, 600))));

    [Fact]
    public void A_progressive_jpeg_with_a_baseline_exif_thumbnail_is_held_whole() =>
        Assert.Equal("progressive JPEG", Buffered(TestImages.WithThumbnail(TestImages.ProgressiveJpeg(800, 600))));

    [Fact]
    public void An_opaque_lossy_webp_decodes_in_rows() =>
        Assert.Null(Buffered(TestImages.Webp(800, 600)));

    [Fact]
    public void A_progressive_jpeg_is_held_whole() =>
        Assert.Equal("progressive JPEG", Buffered(TestImages.ProgressiveJpeg(800, 600)));

    [Fact]
    public void A_lossless_webp_is_held_whole() =>
        Assert.Equal("lossless WebP", Buffered(TestImages.Webp(800, 600, lossless: true)));

    [Fact]
    public void A_transparent_lossy_webp_is_held_whole() =>
        Assert.Equal("transparent WebP", Buffered(TestImages.Webp(800, 600, transparent: true)));

    [Fact]
    public void A_png_is_held_whole() =>
        Assert.Equal("PNG", Buffered(TestImages.Png(80, 60)));
}
