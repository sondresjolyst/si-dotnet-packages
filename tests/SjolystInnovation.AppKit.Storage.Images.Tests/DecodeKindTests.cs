using System.Buffers.Binary;
using SkiaSharp;
using Xunit;

namespace SjolystInnovation.AppKit.Storage.Images.Tests;

public class DecodeKindTests
{
    private static string? Buffered(byte[] file, SKEncodedImageFormat format) => Read(file, format).Buffered;

    // Every file here is 800 by 600, as the codec would read from its header.
    private static DecodeInfo Read(byte[] file, SKEncodedImageFormat format) =>
        DecodeKind.Read(new MemoryStream(file), format, new SKSizeI(800, 600), file.Length);

    private const long Pixels = 800 * 600;

    private static string? Jpeg(byte[] file) => Buffered(file, SKEncodedImageFormat.Jpeg);

    private static string? Webp(byte[] file) => Buffered(file, SKEncodedImageFormat.Webp);

    // The offset just past the first segment after SOI.
    private static int FirstSegmentEnd(byte[] jpeg) => 4 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(4));

    // The offset of the first segment with the given marker.
    private static int SegmentStart(byte[] jpeg, byte marker)
    {
        for (var i = 2; i + 3 < jpeg.Length; i += 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(i + 2)))
        {
            if (jpeg[i + 1] == marker)
                return i;
        }
        throw new InvalidOperationException($"The JPEG has no segment {marker:X2}.");
    }

    // The offset and length of the SOF0 segment, from its marker.
    private static (int Start, int Length) Sof0(byte[] jpeg)
    {
        for (var i = 2; i + 3 < jpeg.Length; i += 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(i + 2)))
        {
            if (jpeg[i + 1] == 0xC0)
                return (i, 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(i + 2)));
        }
        throw new InvalidOperationException("The JPEG has no SOF0 segment.");
    }

    private static byte[] WithRiffSize(byte[] webp)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(webp.AsSpan(4), (uint)(webp.Length - 8));
        return webp;
    }

    [Fact]
    public void A_baseline_jpeg_with_an_exif_thumbnail_decodes_in_rows() =>
        Assert.Null(Jpeg(TestImages.WithThumbnail(TestImages.Jpeg(800, 600))));

    [Fact]
    public void An_opaque_lossy_webp_decodes_in_rows() =>
        Assert.Null(Webp(TestImages.Webp(800, 600)));

    [Fact]
    public void A_progressive_jpeg_is_held_whole() =>
        Assert.Equal("progressive JPEG", Jpeg(TestImages.ProgressiveJpeg(800, 600)));

    [Fact]
    public void A_progressive_jpeg_with_a_baseline_exif_thumbnail_is_held_whole() =>
        Assert.Equal("progressive JPEG", Jpeg(TestImages.WithThumbnail(TestImages.ProgressiveJpeg(800, 600))));

    [Fact]
    public void A_progressive_frame_hidden_behind_a_pseudo_segment_before_a_baseline_decoy_is_held_whole()
    {
        // A decoder skips 0xFF 0x00 as stray bytes and reads the progressive frame. Read as a segment, its
        // length would jump to the baseline decoy.
        var progressive = TestImages.ProgressiveJpeg(800, 600);
        var hidden = progressive[2..^2];
        byte[] file = [0xFF, 0xD8, 0xFF, 0x00, (byte)((hidden.Length + 2) >> 8), (byte)(hidden.Length + 2), .. hidden, .. TestImages.Jpeg(800, 600)[2..]];

        Assert.Equal("nonstandard JPEG", Jpeg(file));
    }

    [Fact]
    public void A_jpeg_with_stray_bytes_between_segments_is_held_whole()
    {
        var jpeg = TestImages.Jpeg(800, 600);
        var end = FirstSegmentEnd(jpeg);

        Assert.Equal("nonstandard JPEG", Jpeg([.. jpeg[..end], 0x12, 0x34, .. jpeg[end..]]));
    }

    [Fact]
    public void A_jpeg_with_two_frame_headers_is_held_whole()
    {
        var jpeg = TestImages.Jpeg(800, 600);
        var (start, length) = Sof0(jpeg);

        Assert.Equal("nonstandard JPEG", Jpeg([.. jpeg[..(start + length)], .. jpeg[start..(start + length)], .. jpeg[(start + length)..]]));
    }

    [Fact]
    public void A_baseline_jpeg_with_a_second_scan_is_held_whole()
    {
        var jpeg = TestImages.Jpeg(800, 600);
        // A scan header for the one gray component, with one byte of data, before EOI.
        byte[] scan = [0xFF, 0xDA, 0, 8, 1, 1, 0, 0, 63, 0, 0];

        Assert.Equal("multi-scan JPEG", Jpeg([.. jpeg[..^2], .. scan, .. jpeg[^2..]]));
    }

    [Fact]
    public void A_baseline_jpeg_whose_first_scan_holds_one_of_its_three_components_is_held_whole()
    {
        var jpeg = TestImages.Jpeg(800, 600);
        var sos = SegmentStart(jpeg, 0xDA);
        byte[] scan = [0xFF, 0xDA, 0, 8, 1, 1, 0, 0, 63, 0, 0];

        Assert.Equal("multi-scan JPEG", Jpeg([.. jpeg[..sos], .. scan, 0xFF, 0xD9]));
    }

    // An extended WebP: a VP8X chunk with the given flags, then the chunks of the simple files after it.
    private static byte[] Extended(byte flags, params byte[][] simple)
    {
        byte[] vp8x = [.. "VP8X"u8, 10, 0, 0, 0, flags, 0, 0, 0, 0x1F, 0x03, 0, 0x57, 0x02, 0];
        return WithRiffSize([.. "RIFF"u8, 0, 0, 0, 0, .. "WEBP"u8, .. vp8x, .. simple.SelectMany(f => f[12..])]);
    }

    [Fact]
    public void An_extended_webp_with_one_vp8_chunk_decodes_in_rows() =>
        Assert.Null(Webp(Extended(0, TestImages.Webp(800, 600))));

    [Fact]
    public void An_extended_webp_with_two_vp8_chunks_is_held_whole() =>
        Assert.Equal("nonstandard WebP", Webp(Extended(0, TestImages.Webp(800, 600), TestImages.Webp(800, 600))));

    [Theory]
    [InlineData(0x10, "transparent WebP")]
    [InlineData(0x02, "animated WebP")]
    public void An_extended_webp_whose_flags_say_transparent_or_animated_is_held_whole(byte flags, string expected) =>
        Assert.Equal(expected, Webp(Extended(flags, TestImages.Webp(800, 600))));

    [Fact]
    public void A_webp_with_a_chunk_out_of_place_is_held_whole()
    {
        byte[] exif = [.. "EXIF"u8, 2, 0, 0, 0, 0, 0];
        byte[] vp8x = [.. "VP8X"u8, 10, 0, 0, 0, .. new byte[10]];

        Assert.Equal("nonstandard WebP", Webp(WithRiffSize([.. TestImages.Webp(800, 600), .. exif])));
        Assert.Equal("nonstandard WebP", Webp(WithRiffSize([.. TestImages.Webp(800, 600), .. vp8x])));
    }

    [Fact]
    public void A_lossless_webp_is_held_whole() =>
        Assert.Equal("lossless WebP", Webp(TestImages.Webp(800, 600, lossless: true)));

    [Fact]
    public void A_transparent_lossy_webp_is_held_whole() =>
        Assert.Equal("transparent WebP", Webp(TestImages.Webp(800, 600, transparent: true)));

    [Fact]
    public void A_webp_whose_riff_size_does_not_match_the_file_is_held_whole() =>
        Assert.Equal("nonstandard WebP", Webp([.. TestImages.Webp(800, 600), 0, 0]));

    [Fact]
    public void A_lossy_webp_with_a_second_image_chunk_is_held_whole()
    {
        var lossless = TestImages.Webp(80, 60, lossless: true);

        Assert.Equal("lossless WebP", Webp(WithRiffSize([.. TestImages.Webp(800, 600), .. lossless[12..]])));
        Assert.Equal("nonstandard WebP", Webp(WithRiffSize([.. TestImages.Webp(800, 600), .. TestImages.Webp(80, 60)[12..]])));
    }

    [Fact]
    public void A_png_is_held_whole() =>
        Assert.Equal("PNG", Buffered(TestImages.Png(80, 60), SKEncodedImageFormat.Png));

    [Fact]
    public void A_baseline_jpeg_cut_short_before_its_end_marker_is_nonstandard() =>
        Assert.Equal("nonstandard JPEG", Jpeg(TestImages.Jpeg(800, 600)[..^2]));

    [Fact]
    public void A_progressive_jpeg_keeps_two_bytes_for_each_sample_of_each_component()
    {
        Assert.Equal(2 * 4 * Pixels, Read(TestImages.ProgressiveJpeg(800, 600, components: 4), SKEncodedImageFormat.Jpeg).WorkingBytes);
        // At 4:2:0 the chroma components have a quarter of the samples. libjpeg pads the 75 rows of luma blocks to 76.
        Assert.Equal(2 * 64 * (100 * 76 + 2 * 50 * 38), Read(TestImages.ProgressiveJpeg(800, 600, components: 3, sampling: 0x22), SKEncodedImageFormat.Jpeg).WorkingBytes);
    }

    [Fact]
    public void A_baseline_jpeg_keeps_its_application_segments()
    {
        var jpeg = TestImages.Jpeg(800, 600);
        var thumbnail = TestImages.WithThumbnail(jpeg);

        // The file gains the EXIF segment and its two marker bytes.
        Assert.Equal(thumbnail.Length - jpeg.Length - 2, Read(thumbnail, SKEncodedImageFormat.Jpeg).WorkingBytes - Read(jpeg, SKEncodedImageFormat.Jpeg).WorkingBytes);
    }

    [Fact]
    public void An_interlaced_png_keeps_every_row_and_a_plain_one_none()
    {
        Assert.Equal(8 * Pixels, Read(TestImages.InterlacedPng16(800, 600), SKEncodedImageFormat.Png).WorkingBytes);
        Assert.Equal(0, Read(TestImages.GrayPng(800, 600), SKEncodedImageFormat.Png).WorkingBytes);
    }

    [Fact]
    public void A_webp_decoder_holds_the_file_and_a_plane_for_any_but_an_opaque_lossy_image()
    {
        var lossy = TestImages.Webp(800, 600);
        var lossless = TestImages.NoiseWebp(800, 600, lossless: true);
        var transparent = TestImages.Webp(800, 600, transparent: true);

        Assert.Equal(lossy.Length, Read(lossy, SKEncodedImageFormat.Webp).WorkingBytes);
        // A lossless image decodes through four bytes a pixel, beside its tables.
        Assert.InRange(Read(lossless, SKEncodedImageFormat.Webp).WorkingBytes, lossless.Length + 4 * Pixels, lossless.Length + 4 * Pixels + (2 << 20));
        // A transparent one keeps an alpha plane, and decodes its lossless alpha stream like a lossless image.
        Assert.True(Read(transparent, SKEncodedImageFormat.Webp).WorkingBytes > transparent.Length + Pixels);
    }

    [Fact]
    public void A_lossless_webp_counts_the_tables_of_each_prefix_code_group()
    {
        // 256 by 256 is 4096 tiles of their own group, each five 256-entry tables of four bytes and a 568-byte record.
        var groups = TestImages.ManyGroupsWebp(256, 256);

        var working = DecodeKind.Read(new MemoryStream(groups), SKEncodedImageFormat.Webp, new SKSizeI(256, 256), groups.Length).WorkingBytes;

        Assert.InRange(working - 4096L * (5 * 256 * 4 + 568), 0, 400 << 10);
    }

    [Fact]
    public void A_lossless_webp_counts_second_level_tables_for_codes_longer_than_8_bits()
    {
        // A green code of 9-bit symbols takes 256 root entries and 48 more in second-level tables.
        var groups = TestImages.ManyGroupsWebp(256, 256, deep: true);

        var working = DecodeKind.Read(new MemoryStream(groups), SKEncodedImageFormat.Webp, new SKSizeI(256, 256), groups.Length).WorkingBytes;

        // The rest is the file, which is larger here, the pixel buffer, and the entropy image.
        Assert.InRange(working - 4096L * ((304 + 4 * 256) * 4 + 568), 0, 600 << 10);
    }

    [Fact(Timeout = 60_000)]
    public async Task A_lossless_webp_that_takes_too_much_work_to_read_gets_no_estimate()
    {
        var webp = TestImages.LargeTransformsWebp();

        var working = await Task.Run(() => DecodeKind.Read(new MemoryStream(webp), SKEncodedImageFormat.Webp, new SKSizeI(16383, 16383), webp.Length).WorkingBytes);

        Assert.Equal(DecodeKind.Unbounded, working);
    }

    [Fact]
    public void A_lossless_webp_with_bytes_after_its_riff_still_counts_its_tables()
    {
        // The check names such a file nonstandard, and libwebp still decodes the RIFF it holds.
        byte[] groups = [.. TestImages.ManyGroupsWebp(256, 256), .. new byte[64]];

        var info = DecodeKind.Read(new MemoryStream(groups), SKEncodedImageFormat.Webp, new SKSizeI(256, 256), groups.Length);

        Assert.Equal("nonstandard WebP", info.Buffered);
        Assert.True(info.WorkingBytes > 4096L * (5 * 256 * 4 + 568), $"The estimate is {info.WorkingBytes} bytes.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_lossless_webp_refused_for_its_size_is_not_read(bool fullSizeFits)
    {
        // 16383 by 16383 takes 1 GiB at four bytes a pixel, over a 224 MiB limit, and is over the bitmap limits.
        var webp = TestImages.LargeTransformsWebp();
        var budget = new WebpLossless.Budget(224 << 20, CancellationToken.None);

        var info = DecodeKind.Read(new MemoryStream(webp), SKEncodedImageFormat.Webp, new SKSizeI(16383, 16383), webp.Length, budget, fullSizeFits);

        Assert.Equal(DecodeKind.Unbounded, info.WorkingBytes);
        Assert.Equal(0, budget.Spent);
    }

    [Fact]
    public void An_animated_frame_reads_its_alpha_at_the_frame_size_on_a_larger_canvas()
    {
        // The alpha stream's predictor image and its group for each 4 by 4 tile read right only at 256 by 256.
        var animated = TestImages.AnimatedAlphaFrame(256, 256, 1024, 1024);

        var working = DecodeKind.Read(new MemoryStream(animated), SKEncodedImageFormat.Webp, new SKSizeI(1024, 1024), animated.Length).WorkingBytes;

        Assert.InRange(working, 4096L * (5 * 256 * 4 + 568), 4096L * (5 * 256 * 4 + 568) + (10 << 20));
    }

    [Fact]
    public void An_animated_frame_whose_header_size_differs_from_its_vp8_size_gets_no_estimate()
    {
        // The VP8 bitstream and the alpha stream are 256 by 256, which reads right, but the frame header says 512.
        var animated = TestImages.AnimatedAlphaFrame(256, 256, 1024, 1024);
        // The ANMF payload starts at byte 52, after the RIFF header and the VP8X and ANIM chunks. Its width less one is at 58.
        animated[58] = 0xFF;
        animated[59] = 0x01;

        var working = DecodeKind.Read(new MemoryStream(animated), SKEncodedImageFormat.Webp, new SKSizeI(1024, 1024), animated.Length).WorkingBytes;

        Assert.Equal(DecodeKind.Unbounded, working);
    }

    [Fact]
    public void An_animated_frame_with_two_image_chunks_gets_no_estimate()
    {
        var lossy = TestImages.Webp(256, 256);
        var lossless = TestImages.ManyGroupsWebp(256, 256);
        var animated = TestImages.AnimatedFrame([.. lossy.AsSpan(12), .. lossless.AsSpan(12)], 256, 256, 256, 256);

        var working = DecodeKind.Read(new MemoryStream(animated), SKEncodedImageFormat.Webp, new SKSizeI(256, 256), animated.Length).WorkingBytes;

        Assert.Equal(DecodeKind.Unbounded, working);
    }

    [Fact]
    public void An_animated_webp_counts_the_tables_of_its_lossless_frames()
    {
        var animated = TestImages.AnimatedWebp(TestImages.ManyGroupsWebp(256, 256), 256, 256);

        var working = DecodeKind.Read(new MemoryStream(animated), SKEncodedImageFormat.Webp, new SKSizeI(256, 256), animated.Length).WorkingBytes;

        Assert.True(working > 4096L * (5 * 256 * 4 + 568), $"The estimate is {working} bytes.");
    }

    [Fact]
    public void A_lossless_webp_whose_header_cannot_be_read_gets_no_estimate()
    {
        var lossless = TestImages.NoiseWebp(800, 600, lossless: true);
        // The VP8L chunk keeps its size, but its header stops after a few bytes.
        var cut = lossless.ToArray();
        Array.Clear(cut, 25, cut.Length - 25);

        Assert.Equal(DecodeKind.Unbounded, Read(cut, SKEncodedImageFormat.Webp).WorkingBytes);
    }

    [Fact]
    public void Only_a_format_that_cannot_carry_alpha_counts_as_opaque()
    {
        Assert.True(Read(TestImages.Jpeg(800, 600), SKEncodedImageFormat.Jpeg).Opaque);
        Assert.True(Read(TestImages.Webp(800, 600), SKEncodedImageFormat.Webp).Opaque);
        Assert.True(Read(TestImages.GrayPng(800, 600), SKEncodedImageFormat.Png).Opaque);
        // A lossless WebP whose header says it uses no alpha can still hold alpha.
        Assert.False(Read(TestImages.NoisyAlphaWebpClaimingOpaque(80, 60), SKEncodedImageFormat.Webp).Opaque);
        Assert.False(Read(TestImages.Png(80, 60), SKEncodedImageFormat.Png).Opaque);
        Assert.False(Read(TestImages.GrayPngWithTransparency(80, 60), SKEncodedImageFormat.Png).Opaque);
    }

    [Fact]
    public void A_lossless_webp_read_stops_once_its_tables_are_over_the_limit()
    {
        var groups = TestImages.ManyGroupsWebp(1024, 1024);

        var info = DecodeKind.Read(new MemoryStream(groups), SKEncodedImageFormat.Webp, new SKSizeI(1024, 1024), groups.Length, costLimit: 64 << 20);

        // The full count is about 350 MiB. The read stops just over the limit, and the image is refused.
        Assert.InRange(info.WorkingBytes, 64 << 20, 80 << 20);
    }

    [Fact]
    public void A_lossless_webp_read_stops_when_its_token_is_canceled()
    {
        var groups = TestImages.ManyGroupsWebp(256, 256);

        Assert.Throws<OperationCanceledException>(() =>
            DecodeKind.Read(new MemoryStream(groups), SKEncodedImageFormat.Webp, new SKSizeI(256, 256), groups.Length, cancellationToken: new CancellationToken(canceled: true)));
    }
}
