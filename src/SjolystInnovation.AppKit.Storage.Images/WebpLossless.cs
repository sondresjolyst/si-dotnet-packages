namespace SjolystInnovation.AppKit.Storage.Images;

/// <summary>
/// Reads the header of a WebP lossless stream the way libwebp 1.5 does, and adds up the resident memory
/// libwebp takes for it next to the pixels: the prefix code tables it fills for every group, the group
/// records, the entropy image that picks a group for each tile, and the transform images. Each prefix code
/// table is sized from its code lengths, as libwebp sizes it. libwebp reserves more for the tables than it
/// fills, but pages it never touches take no resident memory, which is what a container's memory limit
/// counts. A stream this reader cannot follow, or one that takes more work to read than
/// <see cref="WorkLimit"/>, gets no estimate.
/// </summary>
internal static class WebpLossless
{
    /// <summary>The most pixels, symbols, and code lengths read from the lossless streams of one file.</summary>
    internal const long WorkLimit = 32_000_000;

    /// <summary>
    /// What one file's read may still spend: steps of work, and memory beyond which the estimate no longer
    /// matters because the image is refused anyway. Its token stops the read.
    /// </summary>
    internal sealed class Budget(long costLimit, CancellationToken cancellationToken)
    {
        private long _work = WorkLimit;

        /// <summary>The memory over which a read stops and answers more than this.</summary>
        public long CostLimit { get; } = costLimit;

        /// <summary>The steps of work taken so far.</summary>
        public long Spent => WorkLimit - _work;

        /// <summary>Takes <paramref name="steps"/> of work. False once the work runs out.</summary>
        public bool Take(long steps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _work -= steps;
            return _work >= 0;
        }
    }

    private const int NumLiteralCodes = 256;
    private const int NumLengthCodes = 24;
    private const int NumDistanceCodes = 40;
    private const int MaxCacheBits = 11;
    private const int MaxAlphabet = NumLiteralCodes + NumLengthCodes + (1 << MaxCacheBits);
    private const int HuffmanTableBits = 8;
    private const int LengthsTableBits = 7;
    private const int MaxAllowedCodeLength = 15;
    private const int NumCodeLengthCodes = 19;
    private const int ArgbCacheRows = 16;
    // sizeof(HTreeGroup): five table pointers, four ints, and a packed table of 64 eight-byte entries.
    private const long GroupRecordBytes = 5 * 8 + 4 * 4 + 64 * 8;
    // sizeof(HuffmanCode): a byte and a ushort, padded to four.
    private const long CodeEntryBytes = 4;

    private static readonly int[] AlphabetSize = [NumLiteralCodes + NumLengthCodes, NumLiteralCodes, NumLiteralCodes, NumLiteralCodes, NumDistanceCodes];
    private static readonly byte[] CodeLengthCodeOrder = [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
    private static readonly byte[] CodeLengthExtraBits = [2, 3, 7];
    private static readonly byte[] CodeLengthRepeatOffsets = [3, 3, 11];

    /// <summary>
    /// The memory in bytes libwebp takes to decode a VP8L chunk, with the buffer it decodes the pixels into.
    /// Null when the stream cannot be read or takes too much work.
    /// </summary>
    /// <param name="chunk">The payload of the VP8L chunk, from its signature byte.</param>
    /// <param name="work">What the read of this file may still spend.</param>
    public static long? MainImageBytes(ReadOnlySpan<byte> chunk, Budget work)
    {
        var reader = new BitReader(chunk);
        if (reader.Read(8) != 0x2F)
            return null;
        var width = (int)reader.Read(14) + 1;
        var height = (int)reader.Read(14) + 1;
        reader.Read(1);
        if (reader.Read(3) != 0 || reader.Failed)
            return null;
        return StreamBytes(ref reader, width, height, work);
    }

    /// <summary>
    /// The memory in bytes libwebp takes to decode a lossless alpha plane, with the buffer it decodes the
    /// plane through. Null when the stream cannot be read or takes too much work.
    /// </summary>
    /// <param name="stream">The ALPH payload after its header byte.</param>
    /// <param name="width">The width of the image the plane belongs to.</param>
    /// <param name="height">The height of the image the plane belongs to.</param>
    /// <param name="work">What the read of this file may still spend.</param>
    public static long? AlphaBytes(ReadOnlySpan<byte> stream, int width, int height, Budget work)
    {
        var reader = new BitReader(stream);
        return StreamBytes(ref reader, width, height, work);
    }

    // DecodeImageStream at level 0: transforms, a color cache, an optional entropy image, the groups.
    private static long? StreamBytes(ref BitReader reader, int width, int height, Budget work)
    {
        var scratch = new Scratch();
        long kept = 0;
        long peak = 0;
        var xsize = width;
        var seen = 0;
        while (reader.Read(1) == 1)
        {
            var type = (int)reader.Read(2);
            if ((seen & (1 << type)) != 0 || reader.Failed)
                return null;
            seen |= 1 << type;
            if (type is 0 or 1)
            {
                // A predictor or cross-color transform keeps its image of one pixel a tile.
                var bits = 2 + (int)reader.Read(3);
                int w = SubSample(xsize, bits), h = SubSample(height, bits);
                if (SubImage(ref reader, w, h, scratch, work, out _) is not { } decoding)
                    return null;
                peak = Math.Max(peak, kept + decoding);
                kept += 4L * w * h;
            }
            else if (type == 3)
            {
                // A color-indexing transform keeps its palette, expanded to a power of two, and packs pixels.
                var colors = (int)reader.Read(8) + 1;
                var bits = colors > 16 ? 0 : colors > 4 ? 1 : colors > 2 ? 2 : 3;
                if (SubImage(ref reader, colors, 1, scratch, work, out _) is not { } decoding)
                    return null;
                peak = Math.Max(peak, kept + decoding);
                kept += 4L << (8 >> bits);
                xsize = SubSample(xsize, bits);
            }
        }

        if (ReadCacheBits(ref reader) is not { } cacheBits)
            return null;
        var groups = 1;
        if (reader.Read(1) == 1)
        {
            var bits = 2 + (int)reader.Read(3);
            int w = SubSample(xsize, bits), h = SubSample(height, bits);
            if (SubImage(ref reader, w, h, scratch, work, out var largestGroup) is not { } decoding)
                return null;
            peak = Math.Max(peak, kept + decoding);
            kept += 4L * w * h;
            groups = largestGroup + 1;
            // libwebp then maps the group indexes in use to a dense range, through a table of one int each.
            if (groups > 1000 || groups > (long)xsize * height)
                kept += 4L * groups;
        }
        if (reader.Failed)
            return null;

        // libwebp stores every group, or with that map only the groups in use. This counts every group, and
        // stops once the count is over the limit, which refuses the image whatever the rest holds.
        long tables = 0;
        for (var group = 0; group < groups; group++)
        {
            if (kept + tables > work.CostLimit)
                return kept + tables;
            tables += GroupRecordBytes;
            for (var j = 0; j < 5; j++)
            {
                if (ReadCode(ref reader, Alphabet(j, cacheBits), scratch, work) is not { } size)
                    return null;
                tables += CodeEntryBytes * size;
            }
        }
        var cache = cacheBits > 0 ? 4L << cacheBits : 0;
        var pixels = 4L * ((long)xsize * height + width + (long)width * ArgbCacheRows);
        return Math.Max(peak, kept + tables + cache + pixels);
    }

    // DecodeImageStream below level 0: a color cache, one group of prefix codes, and the pixels, which are
    // read only to find where the stream goes on. Returns the memory the image takes while it decodes,
    // and the largest group index among its literal pixels.
    private static long? SubImage(ref BitReader reader, int width, int height, Scratch scratch, Budget work, out int largestGroup)
    {
        largestGroup = 0;
        var pixels = (long)width * height;
        if (!work.Take(pixels) || ReadCacheBits(ref reader) is not { } cacheBits)
            return null;

        var codes = new Code[5];
        long tables = GroupRecordBytes;
        for (var j = 0; j < 5; j++)
        {
            var alphabet = Alphabet(j, cacheBits);
            if (ReadCode(ref reader, alphabet, scratch, work) is not { } size)
                return null;
            codes[j] = Code.Build(scratch.Lengths, alphabet, HuffmanTableBits, size);
            tables += CodeEntryBytes * size;
        }

        var cacheLimit = NumLiteralCodes + NumLengthCodes + (cacheBits > 0 ? 1 << cacheBits : 0);
        long position = 0;
        while (position < pixels)
        {
            var green = codes[0].ReadSymbol(ref reader);
            if (green < NumLiteralCodes)
            {
                var red = codes[1].ReadSymbol(ref reader);
                codes[2].ReadSymbol(ref reader);
                codes[3].ReadSymbol(ref reader);
                // An entropy image keeps the group index in its red and green bytes.
                largestGroup = Math.Max(largestGroup, (red << 8) | green);
                position++;
            }
            else if (green < NumLiteralCodes + NumLengthCodes)
            {
                // A copy repeats pixels already decoded, so it brings no new group index.
                var length = CopyValue(ref reader, green - NumLiteralCodes);
                CopyValue(ref reader, codes[4].ReadSymbol(ref reader));
                if (length > pixels - position)
                    return null;
                position += length;
            }
            else if (green < cacheLimit)
            {
                // So does a pixel from the color cache.
                position++;
            }
            else
            {
                return null;
            }
            if (reader.Failed)
                return null;
        }
        return tables + 4L * pixels + (cacheBits > 0 ? 4L << cacheBits : 0);
    }

    private static int? ReadCacheBits(ref BitReader reader)
    {
        if (reader.Read(1) == 0)
            return 0;
        var bits = (int)reader.Read(4);
        return bits is >= 1 and <= MaxCacheBits ? bits : null;
    }

    private static int Alphabet(int code, int cacheBits) =>
        AlphabetSize[code] + (code == 0 && cacheBits > 0 ? 1 << cacheBits : 0);

    // GetCopyDistance: a length or distance symbol and the extra bits it calls for.
    private static int CopyValue(ref BitReader reader, int symbol)
    {
        if (symbol < 4)
            return symbol + 1;
        var extraBits = (symbol - 2) >> 1;
        var offset = (2 + (symbol & 1)) << extraBits;
        return offset + (int)reader.Read(extraBits) + 1;
    }

    // ReadHuffmanCode: a simple code of one or two symbols, or code lengths coded with a code of their own.
    // Leaves the lengths in scratch and returns the table size libwebp fills, or null for an invalid code.
    private static int? ReadCode(ref BitReader reader, int alphabet, Scratch scratch, Budget work)
    {
        // Every code costs its alphabet: clearing the lengths and sizing the table walk through it.
        if (!work.Take(alphabet))
            return null;
        var lengths = scratch.Lengths;
        Array.Clear(lengths, 0, alphabet);
        if (reader.Read(1) == 1)
        {
            var symbols = (int)reader.Read(1) + 1;
            var firstBits = reader.Read(1) == 0 ? 1 : 8;
            lengths[reader.Read(firstBits)] = 1;
            if (symbols == 2)
                lengths[reader.Read(8)] = 1;
        }
        else
        {
            var codeLengths = scratch.CodeLengths;
            Array.Clear(codeLengths);
            var count = (int)reader.Read(4) + 4;
            for (var i = 0; i < count; i++)
                codeLengths[CodeLengthCodeOrder[i]] = (int)reader.Read(3);
            if (Code.Fill(codeLengths, NumCodeLengthCodes, LengthsTableBits, scratch.LengthBits, scratch.LengthValues) == 0)
                return null;

            var maxSymbol = alphabet;
            if (reader.Read(1) == 1)
            {
                var lengthBits = 2 + 2 * (int)reader.Read(3);
                maxSymbol = 2 + (int)reader.Read(lengthBits);
                if (maxSymbol > alphabet)
                    return null;
            }
            var previous = 8;
            var symbol = 0;
            while (symbol < alphabet)
            {
                if (maxSymbol-- == 0)
                    break;
                var length = Code.ReadSymbol(scratch.LengthBits, scratch.LengthValues, LengthsTableBits, ref reader);
                if (length < 16)
                {
                    lengths[symbol++] = length;
                    if (length != 0)
                        previous = length;
                }
                else
                {
                    var slot = length - 16;
                    var repeat = (int)reader.Read(CodeLengthExtraBits[slot]) + CodeLengthRepeatOffsets[slot];
                    if (symbol + repeat > alphabet)
                        return null;
                    var value = length == 16 ? previous : 0;
                    while (repeat-- > 0)
                        lengths[symbol++] = value;
                }
                if (reader.Failed)
                    return null;
            }
        }
        if (reader.Failed)
            return null;
        var size = Code.Fill(lengths, alphabet, HuffmanTableBits, null, null);
        return size == 0 ? null : size;
    }

    private static int SubSample(int size, int bits) => (int)(((long)size + (1L << bits) - 1) >> bits);

    // Buffers that one read reuses for every code.
    private sealed class Scratch
    {
        public int[] Lengths { get; } = new int[MaxAlphabet];

        public int[] CodeLengths { get; } = new int[NumCodeLengthCodes];

        public byte[] LengthBits { get; } = new byte[1 << LengthsTableBits];

        public ushort[] LengthValues { get; } = new ushort[1 << LengthsTableBits];
    }

    /// <summary>A prefix code as libwebp builds it: a root table and second-level tables, read LSB first.</summary>
    private sealed class Code(byte[] bits, ushort[] values, int rootBits)
    {
        public static Code Build(int[] lengths, int alphabet, int rootBits, int size)
        {
            var bits = new byte[size];
            var values = new ushort[size];
            Fill(lengths, alphabet, rootBits, bits, values);
            return new Code(bits, values, rootBits);
        }

        public int ReadSymbol(ref BitReader reader) => ReadSymbol(bits, values, rootBits, ref reader);

        // ReadSymbol: the root entry, then the second-level entry it points at.
        public static int ReadSymbol(byte[] bits, ushort[] values, int rootBits, ref BitReader reader)
        {
            var peek = reader.Peek(MaxAllowedCodeLength);
            var index = (int)(peek & ((1u << rootBits) - 1));
            var extra = bits[index] - rootBits;
            if (extra > 0)
            {
                reader.Skip(rootBits);
                index += values[index] + (int)((peek >> rootBits) & ((1u << extra) - 1));
            }
            reader.Skip(bits[index]);
            return values[index];
        }

        // BuildHuffmanTable from libwebp's huffman_utils.c. It returns the table size, or 0 for an invalid
        // code. Without tables it only measures, as libwebp does before it fills them.
        public static int Fill(int[] lengths, int alphabet, int rootBits, byte[]? tableBits, ushort[]? tableValues)
        {
            Span<int> count = stackalloc int[MaxAllowedCodeLength + 1];
            Span<int> offset = stackalloc int[MaxAllowedCodeLength + 1];
            var build = tableBits is not null;
            var totalSize = 1 << rootBits;
            for (var symbol = 0; symbol < alphabet; symbol++)
            {
                if (lengths[symbol] > MaxAllowedCodeLength)
                    return 0;
                count[lengths[symbol]]++;
            }
            if (count[0] == alphabet)
                return 0;
            offset[1] = 0;
            for (var len = 1; len < MaxAllowedCodeLength; len++)
            {
                if (count[len] > 1 << len)
                    return 0;
                offset[len + 1] = offset[len] + count[len];
            }
            Span<int> sorted = build ? stackalloc int[alphabet] : default;
            for (var symbol = 0; symbol < alphabet; symbol++)
            {
                var length = lengths[symbol];
                if (length <= 0)
                    continue;
                if (build)
                {
                    if (offset[length] >= alphabet)
                        return 0;
                    sorted[offset[length]++] = symbol;
                }
                else
                {
                    offset[length]++;
                }
            }

            if (offset[MaxAllowedCodeLength] == 1)
            {
                if (build)
                    Replicate(tableBits!, tableValues!, 0, 1, totalSize, 0, (ushort)sorted[0]);
                return totalSize;
            }

            var low = uint.MaxValue;
            var mask = (uint)(totalSize - 1);
            uint key = 0;
            var nodes = 1;
            var open = 1;
            var tableStart = 0;
            var tableSize = 1 << rootBits;
            var next = 0;
            for (int len = 1, step = 2; len <= rootBits; len++, step <<= 1)
            {
                open <<= 1;
                nodes += open;
                open -= count[len];
                if (open < 0)
                    return 0;
                if (!build)
                    continue;
                for (; count[len] > 0; count[len]--)
                {
                    Replicate(tableBits!, tableValues!, (int)key, step, tableSize, (byte)len, (ushort)sorted[next++]);
                    key = NextKey(key, len);
                }
            }
            for (int len = rootBits + 1, step = 2; len <= MaxAllowedCodeLength; len++, step <<= 1)
            {
                open <<= 1;
                nodes += open;
                open -= count[len];
                if (open < 0)
                    return 0;
                for (; count[len] > 0; count[len]--)
                {
                    if ((key & mask) != low)
                    {
                        if (build)
                            tableStart += tableSize;
                        var bits = NextTableBits(count, len, rootBits);
                        tableSize = 1 << bits;
                        totalSize += tableSize;
                        low = key & mask;
                        if (build)
                        {
                            tableBits![low] = (byte)(bits + rootBits);
                            tableValues![low] = (ushort)(tableStart - low);
                        }
                    }
                    if (build)
                        Replicate(tableBits!, tableValues!, tableStart + (int)(key >> rootBits), step, tableSize, (byte)(len - rootBits), (ushort)sorted[next++]);
                    key = NextKey(key, len);
                }
            }
            return nodes == 2 * offset[MaxAllowedCodeLength] - 1 ? totalSize : 0;
        }

        private static void Replicate(byte[] bits, ushort[] values, int start, int step, int end, byte length, ushort value)
        {
            do
            {
                end -= step;
                bits[start + end] = length;
                values[start + end] = value;
            }
            while (end > 0);
        }

        private static uint NextKey(uint key, int len)
        {
            var step = 1u << (len - 1);
            while ((key & step) != 0)
                step >>= 1;
            return step != 0 ? (key & (step - 1)) + step : key;
        }

        private static int NextTableBits(ReadOnlySpan<int> count, int len, int rootBits)
        {
            var left = 1 << (len - rootBits);
            while (len < MaxAllowedCodeLength)
            {
                left -= count[len];
                if (left <= 0)
                    break;
                len++;
                left <<= 1;
            }
            return len - rootBits;
        }
    }

    /// <summary>Reads bits least significant first. A read past the end sets <see cref="Failed"/>.</summary>
    private ref struct BitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private long _position;

        public bool Failed { get; private set; }

        public uint Read(int count)
        {
            var value = Peek(count);
            Skip(count);
            return value;
        }

        // Up to 24 bits from the current position. Bits past the end read as zero.
        public readonly uint Peek(int count)
        {
            if (count == 0)
                return 0;
            var index = _position >> 3;
            ulong window = 0;
            for (var i = 0; i < 4 && index + i < _data.Length; i++)
                window |= (ulong)_data[(int)(index + i)] << (8 * i);
            return (uint)((window >> (int)(_position & 7)) & ((1UL << count) - 1));
        }

        public void Skip(int count)
        {
            _position += count;
            if (_position > 8L * _data.Length)
                Failed = true;
        }
    }
}
