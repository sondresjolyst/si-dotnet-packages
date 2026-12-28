using System.Buffers.Binary;
using SkiaSharp;

namespace SjolystInnovation.AppKit.Storage.Images;

/// <summary>
/// Reads from an image's bytes whether its decoder works through it in rows at a reduced scale, or holds
/// the whole image in memory first. Only a sequential JPEG with every component in one scan, and a lossy
/// WebP without transparency or animation, decode in rows. A progressive or multi-scan JPEG keeps every
/// coefficient, and a lossless, transparent, or animated WebP keeps a full-size plane.
/// </summary>
internal static class DecodeKind
{
    /// <summary>
    /// Names the encoding when its decoder holds the whole image in memory, such as <c>progressive JPEG</c>.
    /// Returns <c>null</c> when it decodes in rows at a reduced scale.
    /// </summary>
    /// <param name="input">The image file, read from its start.</param>
    /// <param name="format">The format the codec found.</param>
    public static string? Buffered(Stream input, SKEncodedImageFormat format) => format switch
    {
        SKEncodedImageFormat.Jpeg => Jpeg(new BufferedStream(input, 64 * 1024)),
        SKEncodedImageFormat.Webp => Webp(input),
        SKEncodedImageFormat.Png => "PNG",
        SKEncodedImageFormat.Gif => "GIF",
        _ => format.ToString().ToUpperInvariant(),
    };

    // Walks the JPEG markers up to the end of the image. The entropy-coded data after each scan header is
    // skipped up to the next marker. Any doubt counts as buffered.
    private static string? Jpeg(Stream input)
    {
        const string Progressive = "progressive JPEG";
        const string MultiScan = "multi-scan JPEG";
        if (input.ReadByte() != 0xFF || input.ReadByte() != 0xD8)
            return MultiScan;
        int frame = -1, components = 0, scans = 0;
        Span<byte> header = stackalloc byte[6];
        var marker = NextMarker(input);
        while (marker >= 0 && marker != 0xD9)
        {
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                marker = NextMarker(input);
                continue;
            }
            var length = ReadUInt16(input);
            if (length < 2)
                return MultiScan;
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                if (frame >= 0 || length < 8)
                    return MultiScan;
                frame = marker;
                if (input.ReadAtLeast(header, 6, throwOnEndOfStream: false) < 6)
                    return MultiScan;
                components = header[5];
                Skip(input, length - 8);
                marker = NextMarker(input);
            }
            else if (marker == 0xDA)
            {
                scans++;
                // A first scan with fewer components than the frame means more scans follow.
                if (input.ReadByte() != components || scans > 1)
                    return frame is 0xC2 or 0xC6 or 0xCA or 0xCE ? Progressive : MultiScan;
                Skip(input, length - 3);
                marker = SkipEntropyData(input);
            }
            else
            {
                Skip(input, length - 2);
                marker = NextMarker(input);
            }
        }
        if (frame is 0xC2 or 0xC6 or 0xCA or 0xCE)
            return Progressive;
        return frame is 0xC0 or 0xC1 && scans == 1 ? null : MultiScan;
    }

    // Reads up to and past a marker's 0xFF bytes and returns the marker, or -1 at the end of the file.
    private static int NextMarker(Stream input)
    {
        int b;
        do
        {
            b = input.ReadByte();
        }
        while (b >= 0 && b != 0xFF);
        while (b == 0xFF)
            b = input.ReadByte();
        return b;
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

    // Walks the RIFF chunks. A lossy image without transparency or animation has a VP8 chunk and none of ALPH, VP8L, ANIM, or ANMF.
    private static string? Webp(Stream input)
    {
        Span<byte> header = stackalloc byte[12];
        if (input.ReadAtLeast(header, 12, throwOnEndOfStream: false) < 12)
            return "WebP";
        bool lossy = false, lossless = false, alpha = false, animated = false;
        Span<byte> chunk = stackalloc byte[8];
        while (input.ReadAtLeast(chunk, 8, throwOnEndOfStream: false) == 8)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            // A chunk with an odd size is padded to an even one.
            var padded = (long)size + (size & 1);
            var fourCc = chunk[..4];
            if (fourCc.SequenceEqual("VP8 "u8))
                lossy = true;
            else if (fourCc.SequenceEqual("VP8L"u8))
                lossless = true;
            else if (fourCc.SequenceEqual("ALPH"u8))
                alpha = true;
            else if (fourCc.SequenceEqual("ANIM"u8) || fourCc.SequenceEqual("ANMF"u8))
                animated = true;
            else if (fourCc.SequenceEqual("VP8X"u8) && size >= 1)
            {
                var flags = input.ReadByte();
                alpha |= flags >= 0 && (flags & 0x10) != 0;
                animated |= flags >= 0 && (flags & 0x02) != 0;
                padded--;
            }
            Skip(input, padded);
        }
        return animated ? "animated WebP"
            : lossless ? "lossless WebP"
            : alpha ? "transparent WebP"
            : lossy ? null
            : "WebP";
    }

    private static int ReadUInt16(Stream input)
    {
        var high = input.ReadByte();
        var low = input.ReadByte();
        return high < 0 || low < 0 ? -1 : (high << 8) | low;
    }

    private static void Skip(Stream input, long count)
    {
        if (count <= 0)
            return;
        if (input.CanSeek)
        {
            input.Seek(count, SeekOrigin.Current);
            return;
        }
        Span<byte> buffer = stackalloc byte[4096];
        while (count > 0)
        {
            var read = input.Read(buffer[..(int)Math.Min(count, buffer.Length)]);
            if (read == 0)
                return;
            count -= read;
        }
    }
}
