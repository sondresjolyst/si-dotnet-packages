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

    /// <summary>A gray PNG with a tRNS chunk that makes one gray level transparent.</summary>
    public static byte[] GrayPngWithTransparency(int width, int height)
    {
        var plain = GrayPng(width, height);
        using var png = new MemoryStream();
        // The signature and the IHDR chunk take the first 33 bytes.
        png.Write(plain, 0, 33);
        WriteChunk(png, "tRNS"u8, [0, 0]);
        png.Write(plain, 33, plain.Length - 33);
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
    /// A progressive JPEG with only its DC scan, every coefficient zero. With one component it is gray, with
    /// four the decoder reads CMYK. <paramref name="sampling"/> is the first component's sampling factors, as
    /// 0x22 for 4:2:0. It takes about a thirty-second of a byte a pixel on disk, while the decoder keeps two
    /// bytes a pixel of coefficients for each component at full resolution.
    /// </summary>
    public static byte[] ProgressiveJpeg(int width, int height, int components = 1, byte sampling = 0x11)
    {
        var jpeg = new List<byte> { 0xFF, 0xD8 };
        void Segment(byte marker, params byte[] body)
        {
            jpeg.AddRange([0xFF, marker, (byte)((body.Length + 2) >> 8), (byte)(body.Length + 2)]);
            jpeg.AddRange(body);
        }
        Segment(0xDB, [0, .. Enumerable.Repeat((byte)1, 64)]);
        var frame = new List<byte> { 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, (byte)components };
        for (var c = 0; c < components; c++)
            frame.AddRange([(byte)(c + 1), c == 0 ? sampling : (byte)0x11, 0]);
        Segment(0xC2, [.. frame]);
        // One Huffman code, a single 0 bit, for a DC difference of zero.
        Segment(0xC4, [0, 1, .. new byte[15], 0]);
        var scan = new List<byte> { (byte)components };
        for (var c = 0; c < components; c++)
            scan.AddRange([(byte)(c + 1), 0]);
        Segment(0xDA, [.. scan, 0, 0, 0]);
        // An interleaved scan codes every block of a unit, one bit each.
        int h = sampling >> 4, v = sampling & 0x0F;
        var units = (long)((width + 8 * h - 1) / (8 * h)) * ((height + 8 * v - 1) / (8 * v));
        var blocks = components == 1 ? (long)((width + 7) / 8) * ((height + 7) / 8) : units * (h * v + components - 1);
        jpeg.AddRange(new byte[(blocks + 7) / 8]);
        jpeg.AddRange([0xFF, 0xD9]);
        return jpeg.ToArray();
    }

    /// <summary>
    /// A black 16-bit RGBA PNG in Adam7 interlace. The decoder keeps every row of it, eight bytes a pixel,
    /// while it takes about a thousandth of that on disk.
    /// </summary>
    public static byte[] InterlacedPng16(int width, int height)
    {
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        (header[8], header[9], header[12]) = (16, 6, 1);
        WriteChunk(png, "IHDR"u8, header);
        using var pixels = new MemoryStream();
        using (var zlib = new ZLibStream(pixels, CompressionLevel.Optimal, leaveOpen: true))
        {
            // The seven passes, each a start and a step in x and y. Each row is a filter byte and eight bytes a pixel.
            (int X, int Y, int Dx, int Dy)[] passes = [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];
            foreach (var (x, y, dx, dy) in passes)
            {
                int passWidth = (width - x + dx - 1) / dx, passHeight = (height - y + dy - 1) / dy;
                if (passWidth <= 0 || passHeight <= 0)
                    continue;
                var row = new byte[1 + passWidth * 8];
                for (var r = 0; r < passHeight; r++)
                    zlib.Write(row);
            }
        }
        WriteChunk(png, "IDAT"u8, pixels.ToArray());
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    /// <summary>
    /// A GIF of one blue frame that fills its <paramref name="width"/> by <paramref name="height"/> screen. Its
    /// LZW codes grow to the longest runs the table holds, so it takes about a thousandth of a byte a pixel.
    /// </summary>
    public static byte[] FlatGif(int width, int height)
    {
        using var gif = new MemoryStream();
        void Short(int value)
        {
            gif.WriteByte((byte)value);
            gif.WriteByte((byte)(value >> 8));
        }
        gif.Write("GIF89a"u8);
        Short(width);
        Short(height);
        // A global table of two colors, blue and red.
        gif.Write([0xF0, 0, 0, 0, 0, 255, 255, 0, 0]);
        gif.WriteByte(0x2C);
        Short(0);
        Short(0);
        Short(width);
        Short(height);
        gif.Write([0, 2]);

        // With every pixel 0, code 0 is one pixel and code k from 6 up is a run of k - 4.
        var codes = new List<byte>();
        int bits = 0, count = 0;
        void Emit(int code, int size)
        {
            bits |= code << count;
            for (count += size; count >= 8; count -= 8, bits >>= 8)
                codes.Add((byte)bits);
        }
        int size = 3, next = 6, run = 1, code = 0;
        Emit(4, size);
        for (var done = 1L; done < (long)width * height; done++)
        {
            if (run + 5 < next)
            {
                code = run + 5;
                run++;
                continue;
            }
            Emit(code, size);
            if (next < 4096)
            {
                next++;
                if (next > (1 << size) && size < 12)
                    size++;
            }
            else
            {
                Emit(4, size);
                (size, next) = (3, 6);
            }
            (code, run) = (0, 1);
        }
        Emit(code, size);
        Emit(5, size);
        if (count > 0)
            codes.Add((byte)bits);
        for (var i = 0; i < codes.Count; i += 255)
        {
            var length = Math.Min(255, codes.Count - i);
            gif.WriteByte((byte)length);
            gif.Write(codes.ToArray(), i, length);
        }
        gif.Write([0, 0x3B]);
        return gif.ToArray();
    }

    /// <summary>
    /// A lossless WebP whose entropy image gives each 4 by 4 tile its own prefix code group, up to the 65536
    /// the format allows. Each group is five one-symbol codes of about 20 bits on disk, while libwebp fills a
    /// 256-entry table for each code and keeps a group record of 568 bytes. With <paramref name="deep"/> set,
    /// each group's green code has 48 symbols of 9 bits, which take 24 second-level tables of 2 entries.
    /// </summary>
    public static byte[] ManyGroupsWebp(int width, int height, bool deep = false, bool predictor = false)
    {
        var bits = new LsbWriter();
        bits.Put(0x2F, 8);
        bits.Put((uint)(width - 1), 14);
        bits.Put((uint)(height - 1), 14);
        bits.Put(0, 1);
        bits.Put(0, 3);
        // With predictor set, a predictor transform at 4 by 4 tiles, whose image size follows the image's.
        if (predictor)
        {
            bits.Put(1, 1);
            bits.Put(0, 2);
            bits.Put(0, 3);
            OneSymbolImage(bits);
        }
        // No more transforms, no color cache, then an entropy image at 4 by 4 tiles.
        bits.Put(0, 1);
        bits.Put(0, 1);
        bits.Put(1, 1);
        bits.Put(0, 3);
        int tilesWide = (width + 3) / 4, tilesHigh = (height + 3) / 4;
        // The entropy image: no color cache, 8-bit uniform codes for green and red, one-symbol codes for the rest.
        bits.Put(0, 1);
        UniformCode(bits, 280);
        UniformCode(bits, 256);
        for (var i = 0; i < 3; i++)
            OneSymbol(bits);
        var groups = Math.Min(65536, tilesWide * tilesHigh);
        for (var i = 0; i < tilesWide * tilesHigh; i++)
        {
            var group = i % groups;
            // Uniform codes of 8 bits are read most significant bit first.
            bits.Put(Reverse8(group & 0xFF), 8);
            bits.Put(Reverse8(group >> 8), 8);
        }
        for (var g = 0; g < groups; g++)
        {
            if (deep)
                NineBitCode(bits);
            else
                OneSymbol(bits);
            for (var c = 1; c < 5; c++)
                OneSymbol(bits);
        }
        bits.Put(0, 32);
        var data = bits.ToArray();
        using var webp = new MemoryStream();
        webp.Write("RIFF"u8);
        var padded = data.Length + (data.Length & 1);
        webp.Write(BitConverter.GetBytes(4 + 8 + padded));
        webp.Write("WEBPVP8L"u8);
        webp.Write(BitConverter.GetBytes(data.Length));
        webp.Write(data);
        if ((data.Length & 1) != 0)
            webp.WriteByte(0);
        return webp.ToArray();
    }

    /// <summary>
    /// A lossless WebP of the largest size, 16383 by 16383, with a predictor transform and an entropy image
    /// at 4 by 4 tiles. Both images are a few bytes, because every code has one symbol, but reading them
    /// means stepping through about 33 million pixels.
    /// </summary>
    public static byte[] LargeTransformsWebp()
    {
        const int side = 16383;
        var bits = new LsbWriter();
        bits.Put(0x2F, 8);
        bits.Put(side - 1, 14);
        bits.Put(side - 1, 14);
        bits.Put(0, 1);
        bits.Put(0, 3);
        // A predictor transform at 4 by 4 tiles, then no more transforms.
        bits.Put(1, 1);
        bits.Put(0, 2);
        bits.Put(0, 3);
        OneSymbolImage(bits);
        bits.Put(0, 1);
        // No color cache, then an entropy image at 4 by 4 tiles and its one group.
        bits.Put(0, 1);
        bits.Put(1, 1);
        bits.Put(0, 3);
        OneSymbolImage(bits);
        for (var c = 0; c < 5; c++)
            OneSymbol(bits);
        bits.Put(0, 32);
        return Riff("VP8L"u8, bits.ToArray());
    }

    // An image whose codes each have one symbol, so its pixels take no bits.
    private static void OneSymbolImage(LsbWriter bits)
    {
        bits.Put(0, 1);
        for (var c = 0; c < 5; c++)
            OneSymbol(bits);
    }

    private static byte[] Riff(ReadOnlySpan<byte> fourCc, byte[] data)
    {
        using var webp = new MemoryStream();
        webp.Write("RIFF"u8);
        webp.Write(BitConverter.GetBytes(4 + 8 + data.Length + (data.Length & 1)));
        webp.Write("WEBP"u8);
        webp.Write(fourCc);
        webp.Write(BitConverter.GetBytes(data.Length));
        webp.Write(data);
        if ((data.Length & 1) != 0)
            webp.WriteByte(0);
        return webp.ToArray();
    }

    /// <summary>
    /// A lossless WebP of random colors and random alpha whose header says it uses no alpha, by its
    /// alpha_is_used bit cleared.
    /// </summary>
    public static byte[] NoisyAlphaWebpClaimingOpaque(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        new Random(width * 3 + height).NextBytes(bitmap.GetPixelSpan());
        using var pixmap = bitmap.PeekPixels();
        using var data = pixmap.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 0))
            ?? throw new InvalidOperationException("SkiaSharp did not encode the WebP.");
        var webp = data.ToArray();
        if (!webp.AsSpan(12, 4).SequenceEqual("VP8L"u8))
            throw new InvalidOperationException("SkiaSharp wrote more than a VP8L chunk.");
        // After the signature byte come 14 bits of width, 14 of height, then the alpha bit: bit 4 of byte 4.
        webp[20 + 4] &= unchecked((byte)~0x10);
        return webp;
    }

    /// <summary>A PNG of random colors with every pixel opaque.</summary>
    public static byte[] NoisyOpaquePng(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        new Random(width * 7 + height).NextBytes(bitmap.GetPixelSpan());
        return Encode(bitmap, SKEncodedImageFormat.Png);
    }

    // A simple code with one symbol, 0, in a one-bit field.
    private static void OneSymbol(LsbWriter bits)
    {
        bits.Put(1, 1);
        bits.Put(0, 1);
        bits.Put(0, 1);
        bits.Put(0, 1);
    }

    // A green code of 232 symbols of 8 bits and 48 of 9, through a code-length code of one bit for 8 and 9.
    private static void NineBitCode(LsbWriter bits)
    {
        bits.Put(0, 1);
        bits.Put(13 - 4, 4);
        foreach (var symbol in new[] { 17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9 })
            bits.Put(symbol is 8 or 9 ? 1u : 0u, 3);
        bits.Put(0, 1);
        for (var s = 0; s < 280; s++)
            bits.Put(s < 232 ? 0u : 1u, 1);
    }

    /// <summary>A RIFF chunk: its name, its size, its payload, and a pad byte to an even size.</summary>
    public static byte[] Chunk(ReadOnlySpan<byte> fourCc, byte[] payload)
    {
        using var chunk = new MemoryStream();
        chunk.Write(fourCc);
        chunk.Write(BitConverter.GetBytes(payload.Length));
        chunk.Write(payload);
        if ((payload.Length & 1) != 0)
            chunk.WriteByte(0);
        return chunk.ToArray();
    }

    /// <summary>An animated WebP of one frame holding <paramref name="frameChunks"/>, with the sizes given.</summary>
    public static byte[] AnimatedFrame(byte[] frameChunks, int frameWidth, int frameHeight, int canvasWidth, int canvasHeight)
    {
        var file = AnimatedWebp([.. new byte[12], .. frameChunks], frameWidth, frameHeight);
        // The canvas size sits in the VP8X chunk, at byte 24 for width and 27 for height, less one each.
        file[24] = (byte)(canvasWidth - 1);
        file[25] = (byte)((canvasWidth - 1) >> 8);
        file[26] = (byte)((canvasWidth - 1) >> 16);
        file[27] = (byte)(canvasHeight - 1);
        file[28] = (byte)((canvasHeight - 1) >> 8);
        file[29] = (byte)((canvasHeight - 1) >> 16);
        return file;
    }

    /// <summary>
    /// An animated WebP whose one frame is a lossy image with lossless alpha: a VP8 bitstream and an ALPH
    /// stream with a predictor transform and a prefix code group for each 4 by 4 tile, both at the frame size,
    /// on a canvas of its own size.
    /// </summary>
    public static byte[] AnimatedAlphaFrame(int frameWidth, int frameHeight, int canvasWidth, int canvasHeight, int? vp8Width = null)
    {
        var lossy = Webp(vp8Width ?? frameWidth, frameHeight);
        var groups = ManyGroupsWebp(frameWidth, frameHeight, predictor: true);
        // The ALPH payload: a header byte for lossless compression, then the VP8L stream after its 5-byte header.
        byte[] alpha = [1, .. groups.AsSpan(20 + 5)];
        return AnimatedFrame([.. Chunk("ALPH"u8, alpha), .. lossy.AsSpan(12)], frameWidth, frameHeight, canvasWidth, canvasHeight);
    }

    /// <summary>An animated WebP of one frame, the VP8L stream of <paramref name="lossless"/>.</summary>
    public static byte[] AnimatedWebp(byte[] lossless, int width, int height)
    {
        var vp8l = lossless[12..];
        using var frame = new MemoryStream();
        void Int24(Stream s, int value)
        {
            s.WriteByte((byte)value);
            s.WriteByte((byte)(value >> 8));
            s.WriteByte((byte)(value >> 16));
        }
        Int24(frame, 0);
        Int24(frame, 0);
        Int24(frame, width - 1);
        Int24(frame, height - 1);
        Int24(frame, 100);
        frame.WriteByte(0);
        frame.Write(vp8l);
        var anmf = frame.ToArray();
        using var webp = new MemoryStream();
        webp.Write("RIFF"u8);
        webp.Write(BitConverter.GetBytes(0));
        webp.Write("WEBPVP8X"u8);
        webp.Write(BitConverter.GetBytes(10));
        webp.Write([0x02, 0, 0, 0]);
        Int24(webp, width - 1);
        Int24(webp, height - 1);
        webp.Write("ANIM"u8);
        webp.Write(BitConverter.GetBytes(6));
        webp.Write([0, 0, 0, 0, 0, 0]);
        webp.Write("ANMF"u8);
        webp.Write(BitConverter.GetBytes(anmf.Length));
        webp.Write(anmf);
        if ((anmf.Length & 1) != 0)
            webp.WriteByte(0);
        var file = webp.ToArray();
        BitConverter.GetBytes(file.Length - 8).CopyTo(file, 4);
        return file;
    }

    // A normal code of 8 bits for each of the first 256 symbols, through a code-length code of lengths 0 and 8.
    private static void UniformCode(LsbWriter bits, int alphabet)
    {
        bits.Put(0, 1);
        bits.Put(12 - 4, 4);
        foreach (var symbol in new[] { 17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8 })
            bits.Put(symbol is 0 or 8 ? 1u : 0u, 3);
        bits.Put(0, 1);
        for (var s = 0; s < alphabet; s++)
            bits.Put(s < 256 ? 1u : 0u, 1);
    }

    private static uint Reverse8(int value)
    {
        uint reversed = 0;
        for (var i = 0; i < 8; i++)
            reversed |= (uint)((value >> i) & 1) << (7 - i);
        return reversed;
    }

    private sealed class LsbWriter
    {
        private readonly List<byte> _bytes = [];
        private int _filled;

        public void Put(uint value, int count)
        {
            for (var i = 0; i < count; i++)
            {
                if (_filled == 0)
                    _bytes.Add(0);
                _bytes[^1] |= (byte)(((value >> i) & 1) << _filled);
                _filled = (_filled + 1) % 8;
            }
        }

        public byte[] ToArray() => [.. _bytes];
    }

    /// <summary>A PNG of random colors and random alpha, which the WebP encoder takes the most memory for.</summary>
    public static byte[] NoisyAlphaPng(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        new Random(width * 7 + height).NextBytes(bitmap.GetPixelSpan());
        return Encode(bitmap, SKEncodedImageFormat.Png);
    }

    /// <summary>A WebP of random colors, lossless or lossy, which no transform shrinks.</summary>
    public static byte[] NoiseWebp(int width, int height, bool lossless)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var pixels = bitmap.GetPixelSpan();
        new Random(width + height).NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;
        using var pixmap = bitmap.PeekPixels();
        using var data = pixmap.Encode(new SKWebpEncoderOptions(lossless ? SKWebpEncoderCompression.Lossless : SKWebpEncoderCompression.Lossy, lossless ? 0 : 80))
            ?? throw new InvalidOperationException("SkiaSharp did not encode the WebP.");
        return data.ToArray();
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
