using System.Buffers.Binary;
using SkiaSharp;

namespace SjolystInnovation.AppKit.Storage.Images;

/// <summary>
/// Reads from an image's bytes whether its decoder works through it in rows at a reduced scale, or holds
/// the whole image in memory first. Only a baseline JPEG with every component in its one scan, and an
/// opaque lossy WebP, decode in rows. A progressive or multi-scan JPEG keeps every coefficient, and a
/// lossless, transparent, or animated WebP keeps a full-size plane. The check fails closed: a file counts
/// as decoding in rows only when its structure is strict and leaves no doubt. Decoders skip stray bytes
/// that this check refuses, so a file cannot show the check one structure and the decoder another.
/// </summary>
internal static class DecodeKind
{
    private const string ProgressiveJpeg = "progressive JPEG";
    private const string MultiScanJpeg = "multi-scan JPEG";
    private const string NonstandardJpeg = "nonstandard JPEG";
    private const string NonstandardWebp = "nonstandard WebP";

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

    // Streams only for SOI, segments back to back, one SOF0 or SOF1, one interleaved scan, and EOI right
    // after that scan's entropy-coded data.
    private static string? Jpeg(Stream input)
    {
        if (input.ReadByte() != 0xFF || input.ReadByte() != 0xD8)
            return NonstandardJpeg;
        var frame = -1;
        var components = 0;
        Span<byte> header = stackalloc byte[6];
        while (true)
        {
            // Between segments the next byte must start a marker. Fill bytes of 0xFF may come first.
            if (input.ReadByte() != 0xFF)
                return NonstandardJpeg;
            int marker;
            do
            {
                marker = input.ReadByte();
            }
            while (marker == 0xFF);
            // 0x00, the restart markers, a second SOI, an EOI, or the end of the file have no place before the scan.
            if (marker is < 0 or 0x00 or 0x01 or (>= 0xD0 and <= 0xD9))
                return NonstandardJpeg;
            var length = ReadUInt16(input);
            if (length < 2)
                return NonstandardJpeg;

            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                if (frame >= 0)
                    return NonstandardJpeg;
                frame = marker;
                if (frame is not (0xC0 or 0xC1))
                    return frame is 0xC2 or 0xC6 or 0xCA or 0xCE ? ProgressiveJpeg : MultiScanJpeg;
                if (length < 8 || input.ReadAtLeast(header, 6, throwOnEndOfStream: false) < 6)
                    return NonstandardJpeg;
                components = header[5];
                if (components == 0 || length != 8 + 3 * components || !Skip(input, length - 8))
                    return NonstandardJpeg;
                continue;
            }

            if (marker == 0xDA)
            {
                // A first scan with fewer components than the frame means more scans follow.
                if (frame < 0 || input.ReadByte() != components || length != 6 + 2 * components)
                    return frame < 0 ? NonstandardJpeg : MultiScanJpeg;
                if (!Skip(input, length - 3))
                    return NonstandardJpeg;
                // Any marker after the scan other than EOI may start another scan.
                return SkipEntropyData(input) == 0xD9 ? null : MultiScanJpeg;
            }

            if (!Skip(input, length - 2))
                return NonstandardJpeg;
        }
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

    // Streams only for a RIFF whose size matches the file, holding either one VP8 chunk, or a VP8X chunk
    // without the alpha or animation flags, metadata chunks, and one VP8 chunk.
    private static string? Webp(Stream input)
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
