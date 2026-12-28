using System.Buffers.Binary;
using System.IO.Compression;
using SkiaSharp;

namespace SjolystInnovation.AppKit.Storage.Images.Tests;

/// <summary>Real images made with SkiaSharp for the tests.</summary>
internal static class TestImages
{
    /// <summary>A marker in the stored top-left quarter.</summary>
    public static readonly SKColor TopLeft = SKColors.Red;
    /// <summary>A marker in the stored top-right quarter.</summary>
    public static readonly SKColor TopRight = SKColors.Lime;
    /// <summary>The rest of the image.</summary>
    public static readonly SKColor Rest = SKColors.Blue;

    /// <summary>Draws an image with a red top-left and a green top-right quarter on blue.</summary>
    public static SKBitmap Marked(int width, int height)
    {
        var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(Rest);
        using var red = new SKPaint { Color = TopLeft };
        using var green = new SKPaint { Color = TopRight };
        canvas.DrawRect(0, 0, width / 2f, height / 2f, red);
        canvas.DrawRect(width / 2f, 0, width / 2f, height / 2f, green);
        return bitmap;
    }

    public static byte[] Encode(SKBitmap bitmap, SKEncodedImageFormat format, int quality = 90)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, quality);
        return data.ToArray();
    }

    public static byte[] Png(int width, int height)
    {
        using var bitmap = Marked(width, height);
        return Encode(bitmap, SKEncodedImageFormat.Png);
    }

    public static byte[] Jpeg(int width, int height, SKEncodedOrigin origin = SKEncodedOrigin.TopLeft)
    {
        using var bitmap = Marked(width, height);
        var jpeg = Encode(bitmap, SKEncodedImageFormat.Jpeg);
        return origin == SKEncodedOrigin.TopLeft ? jpeg : InsertExifOrientation(jpeg, origin);
    }

    /// <summary>
    /// A grayscale PNG whose header says <paramref name="width"/> by <paramref name="height"/>. Its pixels are
    /// all black, so it compresses to about a thousandth of its decoded size. With <paramref name="rows"/>
    /// set, only that many rows follow, as in a crafted file whose header lies about its size.
    /// </summary>
    public static byte[] GrayPng(int width, int height, int? rows = null)
    {
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        WriteChunk(png, "IHDR"u8, header);
        using var pixels = new MemoryStream();
        using (var zlib = new ZLibStream(pixels, CompressionLevel.Optimal, leaveOpen: true))
        {
            // Each row is a filter byte and one byte a pixel.
            var row = new byte[width + 1];
            for (var y = 0; y < (rows ?? height); y++)
                zlib.Write(row);
        }
        WriteChunk(png, "IDAT"u8, pixels.ToArray());
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream png, ReadOnlySpan<byte> type, byte[] data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        png.Write(number);
        png.Write(type);
        png.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(number, Crc32([.. type, .. data]));
        png.Write(number);
    }

    private static uint Crc32(byte[] bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }

    /// <summary>A small JPEG whose frame header says <paramref name="width"/> by <paramref name="height"/>.</summary>
    public static byte[] JpegClaiming(int width, int height)
    {
        var jpeg = Jpeg(64, 48);
        for (var i = 2; i + 8 < jpeg.Length; i++)
        {
            if (jpeg[i] != 0xFF || jpeg[i + 1] != 0xC0)
                continue;
            BinaryPrimitives.WriteUInt16BigEndian(jpeg.AsSpan(i + 5), (ushort)height);
            BinaryPrimitives.WriteUInt16BigEndian(jpeg.AsSpan(i + 7), (ushort)width);
            return jpeg;
        }
        throw new InvalidOperationException("The JPEG has no baseline frame header.");
    }

    /// <summary>
    /// A grayscale progressive JPEG with only its DC scan, every coefficient zero. It takes about a thirty-second
    /// of a byte a pixel on disk, while the decoder keeps two bytes a pixel of coefficients.
    /// </summary>
    public static byte[] ProgressiveJpeg(int width, int height)
    {
        var jpeg = new List<byte> { 0xFF, 0xD8 };
        void Segment(byte marker, params byte[] body)
        {
            jpeg.AddRange([0xFF, marker, (byte)((body.Length + 2) >> 8), (byte)(body.Length + 2)]);
            jpeg.AddRange(body);
        }
        Segment(0xDB, [0, .. Enumerable.Repeat((byte)1, 64)]);
        Segment(0xC2, 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 1, 1, 0x11, 0);
        // One Huffman code, a single 0 bit, for a DC difference of zero.
        Segment(0xC4, [0, 1, .. new byte[15], 0]);
        Segment(0xDA, 1, 1, 0, 0, 0, 0);
        var blocks = (long)((width + 7) / 8) * ((height + 7) / 8);
        jpeg.AddRange(new byte[(blocks + 7) / 8]);
        jpeg.AddRange([0xFF, 0xD9]);
        return jpeg.ToArray();
    }

    /// <summary>Encodes the marked image as WebP, lossless or lossy.</summary>
    public static byte[] Webp(int width, int height, bool lossless = false, bool transparent = false)
    {
        using var bitmap = Marked(width, height);
        if (transparent)
            bitmap.Erase(SKColors.Transparent, new SKRectI(0, 0, width / 4, height / 4));
        using var pixels = bitmap.PeekPixels();
        using var data = pixels.Encode(new SKWebpEncoderOptions(lossless ? SKWebpEncoderCompression.Lossless : SKWebpEncoderCompression.Lossy, lossless ? 0 : 80))
            ?? throw new InvalidOperationException("SkiaSharp did not encode the WebP.");
        return data.ToArray();
    }

    /// <summary>Adds an EXIF segment that holds a baseline thumbnail JPEG, as phone cameras write.</summary>
    public static byte[] WithThumbnail(byte[] jpeg)
    {
        byte[] payload = [.. "Exif"u8, 0, 0, .. Jpeg(160, 120)];
        var length = payload.Length + 2;
        return [.. jpeg[..2], 0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. payload, .. jpeg[2..]];
    }

    /// <summary>A file with a PNG signature that no decoder can read.</summary>
    public static byte[] BrokenPng() => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. "this is not really an image"u8];

    /// <summary>Reads the size of an encoded image.</summary>
    public static (int Width, int Height) SizeOf(byte[] encoded)
    {
        using var bitmap = SKBitmap.Decode(encoded);
        return (bitmap.Width, bitmap.Height);
    }

    /// <summary>Decodes an image and reads the color in the middle of each quarter.</summary>
    public static (SKColor TopLeft, SKColor TopRight, SKColor BottomLeft, SKColor BottomRight) Quarters(byte[] encoded)
    {
        using var bitmap = SKBitmap.Decode(encoded);
        int x1 = bitmap.Width / 4, x2 = bitmap.Width * 3 / 4, y1 = bitmap.Height / 4, y2 = bitmap.Height * 3 / 4;
        return (bitmap.GetPixel(x1, y1), bitmap.GetPixel(x2, y1), bitmap.GetPixel(x1, y2), bitmap.GetPixel(x2, y2));
    }

    /// <summary>Checks whether two colors are the same, give or take lossy compression.</summary>
    public static bool Near(SKColor a, SKColor b) =>
        Math.Abs(a.Red - b.Red) < 60 && Math.Abs(a.Green - b.Green) < 60 && Math.Abs(a.Blue - b.Blue) < 60;

    /// <summary>
    /// Splices an EXIF APP1 segment with one orientation tag in after the SOI marker. Skia writes no EXIF of
    /// its own.
    /// </summary>
    public static byte[] InsertExifOrientation(byte[] jpeg, SKEncodedOrigin origin)
    {
        // A little-endian TIFF header with one IFD entry: tag 0x0112 (orientation), type SHORT.
        var tiff = new List<byte>();
        tiff.AddRange("II"u8.ToArray());
        tiff.AddRange(BitConverter.GetBytes((ushort)42));
        tiff.AddRange(BitConverter.GetBytes(8u));
        tiff.AddRange(BitConverter.GetBytes((ushort)1));
        tiff.AddRange(BitConverter.GetBytes((ushort)0x0112));
        tiff.AddRange(BitConverter.GetBytes((ushort)3));
        tiff.AddRange(BitConverter.GetBytes(1u));
        tiff.AddRange(BitConverter.GetBytes((ushort)origin));
        tiff.AddRange(BitConverter.GetBytes((ushort)0));
        tiff.AddRange(BitConverter.GetBytes(0u));

        var payload = new List<byte>("Exif"u8.ToArray()) { 0, 0 };
        payload.AddRange(tiff);
        var length = payload.Count + 2;
        var segment = new List<byte> { 0xFF, 0xE1, (byte)(length >> 8), (byte)(length & 0xFF) };
        segment.AddRange(payload);

        var withExif = new List<byte>(jpeg[..2]);
        withExif.AddRange(segment);
        withExif.AddRange(jpeg[2..]);
        return withExif.ToArray();
    }
}
