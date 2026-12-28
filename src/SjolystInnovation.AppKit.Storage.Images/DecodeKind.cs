using System.Buffers.Binary;
using SkiaSharp;

namespace SjolystInnovation.AppKit.Storage.Images;

/// <summary>What <see cref="DecodeKind.Read"/> finds in an image's bytes.</summary>
/// <param name="Buffered">
/// The encoding when its decoder holds the whole image in memory, such as <c>progressive JPEG</c>, or
/// <c>null</c> when it decodes in rows at a reduced scale.
/// </param>
/// <param name="WorkingBytes">
/// The memory in bytes that the decoder takes on top of the bitmap it decodes into, at any scale.
/// </param>
/// <param name="Opaque">
/// True when the format cannot carry alpha: a JPEG, a PNG of gray or RGB without a tRNS chunk, or an
/// opaque lossy WebP. A header flag that says opaque is not enough.
/// </param>
internal readonly record struct DecodeInfo(string? Buffered, long WorkingBytes, bool Opaque = false);

/// <summary>
/// Reads from an image's bytes whether its decoder works through it in rows at a reduced scale, or holds
/// the whole image in memory first, and how much memory the decoder takes. Only a baseline JPEG with every
/// component in its one scan, and an opaque lossy WebP, decode in rows. A progressive or multi-scan JPEG
/// keeps every coefficient, an interlaced PNG keeps every row, and a lossless, transparent, or animated WebP
/// keeps a full-size plane, beside the prefix code tables that <see cref="WebpLossless"/> reads from its
/// header. The check fails closed: a file counts as decoding in rows only when its structure is strict and
/// leaves no doubt, a file it cannot read gets the most memory any decoder takes, and a lossless stream it
/// cannot read gets no estimate, so it is refused. Decoders skip stray bytes that this check refuses, so a file cannot show the check one structure
/// and the decoder another. The WebP check seeks, so it needs a seekable stream and names any other stream
/// a nonstandard WebP.
/// </summary>
internal static class DecodeKind
{
    private const string ProgressiveJpeg = "progressive JPEG";
    private const string MultiScanJpeg = "multi-scan JPEG";
    private const string NonstandardJpeg = "nonstandard JPEG";
    private const string NonstandardWebp = "nonstandard WebP";

    // The most a decoder takes a pixel, measured for a four-component JPEG and a 16-bit RGBA interlaced PNG.
    private const long MostBytesPerPixel = 8;
    // A libjpeg coefficient is two bytes, for each sample of each component.
    private const long BytesPerCoefficient = 2;
    /// <summary>The estimate for a lossless WebP stream that cannot be read, more than any limit allows.</summary>
    internal const long Unbounded = 1L << 50;

    /// <summary>Reads how an image decodes and how much memory its decoder takes.</summary>
    /// <param name="input">The image file, read from its start.</param>
    /// <param name="format">The format the codec found.</param>
    /// <param name="size">The size the codec read from the header.</param>
    /// <param name="fileBytes">The size of the file, which the WebP decoder holds in memory.</param>
    /// <param name="costLimit">The memory over which the read of a lossless WebP stops, since the image is refused anyway.</param>
    /// <param name="cancellationToken">A token that stops the read.</param>
    public static DecodeInfo Read(Stream input, SKEncodedImageFormat format, SKSizeI size, long fileBytes,
        long costLimit = Unbounded, CancellationToken cancellationToken = default)
    {
        var pixels = (long)size.Width * size.Height;
        return format switch
        {
            SKEncodedImageFormat.Jpeg => Jpeg(new BufferedStream(input, 64 * 1024), pixels) with { Opaque = true },
            SKEncodedImageFormat.Webp => Webp(input, size, fileBytes, new WebpLossless.Budget(costLimit, cancellationToken)),
            SKEncodedImageFormat.Png => Png(input, pixels),
            // Measured: a GIF decode goes through a full-size frame of four bytes a pixel.
            SKEncodedImageFormat.Gif => new("GIF", 4 * pixels),
            _ => new(format.ToString().ToUpperInvariant(), MostBytesPerPixel * pixels),
        };
    }

    // Streams only for SOI, segments back to back, one SOF0 or SOF1, one interleaved scan, and EOI right
    // after that scan's entropy-coded data. Any other JPEG keeps the coefficients its frame header sizes.
    private static DecodeInfo Jpeg(Stream input, long pixels)
    {
        var unknown = new DecodeInfo(NonstandardJpeg, MostBytesPerPixel * pixels);
        if (input.ReadByte() != 0xFF || input.ReadByte() != 0xD8)
            return unknown;
        var frame = -1;
        var components = 0;
        long coefficients = 0;
        // The codec keeps the application segments, such as EXIF, XMP, and ICC, in memory while it decodes.
        long segments = 0;
        Span<byte> header = stackalloc byte[6];
        Span<byte> sampling = stackalloc byte[3 * 255];
        while (true)
        {
            var nonstandard = frame < 0 ? unknown : new DecodeInfo(NonstandardJpeg, coefficients);
            // Between segments the next byte must start a marker. Fill bytes of 0xFF may come first.
            if (input.ReadByte() != 0xFF)
                return nonstandard;
            int marker;
            do
            {
                marker = input.ReadByte();
            }
            while (marker == 0xFF);
            // 0x00, the restart markers, a second SOI, an EOI, or the end of the file have no place before the scan.
            if (marker is < 0 or 0x00 or 0x01 or (>= 0xD0 and <= 0xD9))
                return nonstandard;
            var length = ReadUInt16(input);
            if (length < 2)
                return nonstandard;

            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                if (frame >= 0)
                    return nonstandard;
                if (length < 8 || input.ReadAtLeast(header, 6, throwOnEndOfStream: false) < 6)
                    return unknown;
                components = header[5];
                if (components == 0 || length != 8 + 3 * components)
                    return unknown;
                var frameComponents = sampling[..(3 * components)];
                if (input.ReadAtLeast(frameComponents, frameComponents.Length, throwOnEndOfStream: false) < frameComponents.Length
                    || Samples(BinaryPrimitives.ReadUInt16BigEndian(header[3..]), BinaryPrimitives.ReadUInt16BigEndian(header[1..]), frameComponents) is not { } samples)
                    return unknown;
                frame = marker;
                coefficients = BytesPerCoefficient * samples;
                if (frame is not (0xC0 or 0xC1))
                    return new(frame is 0xC2 or 0xC6 or 0xCA or 0xCE ? ProgressiveJpeg : MultiScanJpeg, coefficients);
                continue;
            }

            if (marker == 0xDA)
            {
                if (frame < 0)
                    return unknown;
                // A first scan with fewer components than the frame means more scans follow.
                if (input.ReadByte() != components || length != 6 + 2 * components)
                    return new(MultiScanJpeg, coefficients);
                if (!Skip(input, length - 3))
                    return nonstandard;
                // Any marker after the scan other than EOI may start another scan. A file that ends first is cut short.
                return SkipEntropyData(input) switch
                {
                    0xD9 => new(null, segments),
                    < 0 => nonstandard,
                    _ => new(MultiScanJpeg, coefficients),
                };
            }

            if (marker is >= 0xE0 and <= 0xEF)
                segments += length;
            if (!Skip(input, length - 2))
                return nonstandard;
        }
    }

    // The samples libjpeg keeps for a whole frame: the blocks of each component, padded to its sampling
    // factors as libjpeg pads them, 64 samples each. Null when a sampling factor is outside 1 to 4.
    private static long? Samples(int width, int height, ReadOnlySpan<byte> components)
    {
        int maxH = 0, maxV = 0;
        for (var i = 0; i < components.Length; i += 3)
        {
            int h = components[i + 1] >> 4, v = components[i + 1] & 0x0F;
            if (h is < 1 or > 4 || v is < 1 or > 4)
                return null;
            (maxH, maxV) = (Math.Max(maxH, h), Math.Max(maxV, v));
        }
        long samples = 0;
        for (var i = 0; i < components.Length; i += 3)
        {
            int h = components[i + 1] >> 4, v = components[i + 1] & 0x0F;
            var blocksWide = RoundUp(Ceiling((long)width * h, 8L * maxH), h);
            var blocksHigh = RoundUp(Ceiling((long)height * v, 8L * maxV), v);
            samples += blocksWide * blocksHigh * 64;
        }
        return samples;
    }

    private static long Ceiling(long value, long divisor) => (value + divisor - 1) / divisor;

    private static long RoundUp(long value, long multiple) => Ceiling(value, multiple) * multiple;

    // An interlaced PNG keeps every row as libpng hands them over: a palette index in one byte, gray and RGB
    // with room for the alpha channel that a tRNS chunk adds, and 16-bit samples in two bytes. A PNG whose
    // header cannot be read gets the most.
    private static DecodeInfo Png(Stream input, long pixels)
    {
        Span<byte> header = stackalloc byte[29];
        if (input.ReadAtLeast(header, 29, throwOnEndOfStream: false) < 29 || !header[12..16].SequenceEqual("IHDR"u8))
            return new("PNG", MostBytesPerPixel * pixels);
        var opaque = header[25] is 0 or 2 && !HasTransparencyChunk(input);
        return new("PNG", PngRows(header, pixels), opaque);
    }

    // Walks the chunks after IHDR up to the first IDAT, where a tRNS chunk would have to come. A stream it
    // cannot walk counts as having one.
    private static bool HasTransparencyChunk(Stream input)
    {
        // The header read stops before the IHDR checksum.
        if (!Skip(input, 4))
            return true;
        Span<byte> chunk = stackalloc byte[8];
        while (input.ReadAtLeast(chunk, 8, throwOnEndOfStream: false) == 8)
        {
            var type = chunk[4..];
            if (type.SequenceEqual("tRNS"u8))
                return true;
            if (type.SequenceEqual("IDAT"u8))
                return false;
            if (!Skip(input, BinaryPrimitives.ReadUInt32BigEndian(chunk) + 4L))
                return true;
        }
        return true;
    }

    private static long PngRows(ReadOnlySpan<byte> header, long pixels)
    {
        var depth = header[24];
        var interlace = header[28];
        int? channels = header[25] switch
        {
            0 => 2,
            2 => 4,
            3 => 1,
            4 => 2,
            6 => 4,
            _ => null,
        };
        if (channels is null || depth is not (1 or 2 or 4 or 8 or 16) || interlace > 1)
            return MostBytesPerPixel * pixels;
        return interlace == 0 ? 0 : pixels * channels.Value * (depth == 16 ? 2 : 1);
    }

    // In entropy-coded data, 0xFF 0x00 is a data byte and 0xFF 0xD0 to 0xD7 is a restart. Anything else after 0xFF is the next marker.
    private static int SkipEntropyData(Stream input)
    {
        while (true)
        {
            var b = input.ReadByte();
            if (b < 0)
                return -1;
            if (b != 0xFF)
                continue;
            while (b == 0xFF)
                b = input.ReadByte();
            if (b is < 0 or (not 0x00 and not (>= 0xD0 and <= 0xD7)))
                return b;
        }
    }

    // The decoder holds the whole file in memory. An opaque lossy image decodes in rows. A lossless image
    // decodes through a buffer of four bytes a pixel and keeps the prefix code tables its header lists.
    // A transparent one adds an alpha plane of one byte a pixel, which a lossless alpha stream decodes like
    // a lossless image. An animated one keeps a canvas and a frame, plus the largest frame's lossless streams.
    private static DecodeInfo Webp(Stream input, SKSizeI size, long fileBytes, WebpLossless.Budget work)
    {
        var pixels = (long)size.Width * size.Height;
        var chunks = new List<WebpChunk>();
        var kind = WebpKind(input, chunks);
        if (kind is null)
            return new(null, fileBytes, Opaque: true);
        if (kind == NonstandardWebp)
        {
            // libwebp may still decode the chunks of a file this check does not accept, so its lossless
            // chunks count too. A stream that cannot be walked at all gets no estimate.
            if (!input.CanSeek || !ScanChunks(input, chunks))
                return new(kind, Unbounded);
        }
        long lossless = 0;
        foreach (var chunk in chunks)
        {
            if (lossless > work.CostLimit)
                break;
            long? bytes = chunk.FourCc switch
            {
                "VP8L" => WebpLossless.MainImageBytes(ReadChunk(input, chunk), work),
                "ALPH" => AlphaBytes(ReadChunk(input, chunk), size.Width, size.Height, work),
                // Each frame is decoded on its own, so the largest one counts.
                "ANMF" => FrameBytes(input, chunk, work) is { } frame ? Math.Max(0, frame - lossless) : null,
                _ => 0,
            };
            if (bytes is null)
                return new(kind, Unbounded);
            lossless += bytes.Value;
        }
        var planes = kind switch
        {
            "transparent WebP" => pixels,
            "animated WebP" or NonstandardWebp => MostBytesPerPixel * pixels,
            _ => 0,
        };
        return new(kind, fileBytes + planes + lossless);
    }

    // Lists the VP8L, ALPH, and ANMF chunks of a RIFF, up to its stated end or the end of the file, whichever
    // comes first, as libwebp reads them. False when a chunk runs past that end.
    private static bool ScanChunks(Stream input, List<WebpChunk> chunks)
    {
        chunks.Clear();
        Span<byte> header = stackalloc byte[12];
        input.Seek(0, SeekOrigin.Begin);
        if (input.ReadAtLeast(header, 12, throwOnEndOfStream: false) < 12)
            return false;
        var end = Math.Min(input.Length, 8 + (long)BinaryPrimitives.ReadUInt32LittleEndian(header[4..]));
        Span<byte> chunk = stackalloc byte[8];
        while (input.Position + 8 <= end)
        {
            input.ReadExactly(chunk);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (input.Position + size > end)
                return false;
            var fourCc = chunk[..4];
            if (fourCc.SequenceEqual("VP8L"u8) || fourCc.SequenceEqual("ALPH"u8) || fourCc.SequenceEqual("ANMF"u8))
                chunks.Add(new(System.Text.Encoding.ASCII.GetString(fourCc), input.Position, (int)size));
            input.Seek(input.Position + size + (size & 1), SeekOrigin.Begin);
        }
        return true;
    }

    // An ALPH payload: a header byte whose low two bits name the compression, 1 for lossless.
    private static long? AlphaBytes(byte[] payload, int width, int height, WebpLossless.Budget work)
    {
        if (payload.Length == 0)
            return null;
        return (payload[0] & 3) switch
        {
            0 => 0,
            1 => WebpLossless.AlphaBytes(payload.AsSpan(1), width, height, work),
            _ => null,
        };
    }

    // An ANMF payload: the frame's position and size, then its ALPH, VP8, or VP8L chunks.
    private static long? FrameBytes(Stream input, WebpChunk frame, WebpLossless.Budget work)
    {
        var payload = ReadChunk(input, frame);
        if (payload.Length < 16)
            return null;
        var width = (int)(ReadUInt24(payload, 6) + 1);
        var height = (int)(ReadUInt24(payload, 9) + 1);
        long total = 0;
        for (var at = 16; at < payload.Length;)
        {
            if (payload.Length - at < 8)
                return null;
            var fourCc = System.Text.Encoding.ASCII.GetString(payload, at, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(at + 4));
            if (size > payload.Length - at - 8)
                return null;
            var data = payload.AsSpan(at + 8, (int)size);
            long? bytes = fourCc switch
            {
                "VP8L" => WebpLossless.MainImageBytes(data, work),
                "ALPH" => AlphaBytes(data.ToArray(), width, height, work),
                _ => 0,
            };
            if (bytes is null)
                return null;
            total += bytes.Value;
            at += 8 + (int)size + (int)(size & 1);
        }
        return total;
    }

    private static uint ReadUInt24(byte[] data, int at) => (uint)(data[at] | (data[at + 1] << 8) | (data[at + 2] << 16));

    private static byte[] ReadChunk(Stream input, WebpChunk chunk)
    {
        var payload = new byte[chunk.Size];
        input.Seek(chunk.Position, SeekOrigin.Begin);
        input.ReadExactly(payload);
        return payload;
    }

    // A chunk the WebP check found: its name, where its payload starts, and its size.
    private readonly record struct WebpChunk(string FourCc, long Position, int Size);

    // Streams only for a RIFF whose size matches the file, holding either one VP8 chunk, or a VP8X chunk
    // without the alpha or animation flags, metadata chunks, and one VP8 chunk. Lists the image chunks.
    private static string? WebpKind(Stream input, List<WebpChunk> chunks)
    {
        Span<byte> header = stackalloc byte[12];
        if (!input.CanSeek || input.ReadAtLeast(header, 12, throwOnEndOfStream: false) < 12
            || !header[..4].SequenceEqual("RIFF"u8) || !header[8..].SequenceEqual("WEBP"u8))
            return NonstandardWebp;
        var end = 8 + (long)BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        if (end != input.Length)
            return NonstandardWebp;

        bool extended = false, lossy = false, lossless = false, alpha = false, animated = false, odd = false;
        var first = true;
        Span<byte> chunk = stackalloc byte[8];
        while (input.Position < end)
        {
            if (input.ReadAtLeast(chunk, 8, throwOnEndOfStream: false) < 8)
                return NonstandardWebp;
            var fourCc = chunk[..4];
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            var next = input.Position + size + (size & 1);
            if (next > end)
                return NonstandardWebp;
            if (fourCc.SequenceEqual("VP8L"u8) || fourCc.SequenceEqual("ALPH"u8) || fourCc.SequenceEqual("ANMF"u8))
                chunks.Add(new(System.Text.Encoding.ASCII.GetString(fourCc), input.Position, (int)size));
            if (fourCc.SequenceEqual("VP8X"u8))
            {
                if (!first || size != 10)
                    return NonstandardWebp;
                var flags = input.ReadByte();
                extended = true;
                alpha |= (flags & 0x10) != 0;
                animated |= (flags & 0x02) != 0;
            }
            else if (fourCc.SequenceEqual("VP8 "u8))
            {
                odd |= lossy;
                lossy = true;
            }
            else if (fourCc.SequenceEqual("VP8L"u8))
                lossless = true;
            else if (fourCc.SequenceEqual("ALPH"u8))
                alpha = true;
            else if (fourCc.SequenceEqual("ANIM"u8) || fourCc.SequenceEqual("ANMF"u8))
                animated = true;
            else if (!extended || !(fourCc.SequenceEqual("ICCP"u8) || fourCc.SequenceEqual("EXIF"u8) || fourCc.SequenceEqual("XMP "u8)))
                odd = true;
            first = false;
            input.Seek(next, SeekOrigin.Begin);
        }

        return animated ? "animated WebP"
            : lossless ? "lossless WebP"
            : alpha ? "transparent WebP"
            : odd || !lossy ? NonstandardWebp
            : null;
    }

    private static int ReadUInt16(Stream input)
    {
        var high = input.ReadByte();
        var low = input.ReadByte();
        return high < 0 || low < 0 ? -1 : (high << 8) | low;
    }

    // Skips bytes and tells whether the file had that many.
    private static bool Skip(Stream input, long count)
    {
        if (count < 0)
            return false;
        if (input.CanSeek)
        {
            if (input.Position + count > input.Length)
                return false;
            input.Seek(count, SeekOrigin.Current);
            return true;
        }
        Span<byte> buffer = stackalloc byte[4096];
        while (count > 0)
        {
            var read = input.Read(buffer[..(int)Math.Min(count, buffer.Length)]);
            if (read == 0)
                return false;
            count -= read;
        }
        return true;
    }
}
