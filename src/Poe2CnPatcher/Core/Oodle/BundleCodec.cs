using System.Buffers.Binary;

namespace Poe2CnPatcher.Core.Bundles;

public sealed class BundleHeader
{
    public const int DefaultChunkSize = 262144;

    public int UncompressedSize { get; init; }
    public int TotalPayloadSize { get; init; }
    public int HeadPayloadSize { get; init; }
    public int Encoder { get; init; }
    public int ChunkedFlag { get; init; }
    public long UncompressedSize64 { get; init; }
    public long TotalPayloadSize64 { get; init; }
    public int ChunkCount { get; init; }
    public int ChunkSize { get; init; }
    public int[] ChunkCompressedSizes { get; init; } = [];
    public int DataOffset { get; init; }
}

public static class BundleCodec
{
    public static BundleHeader ReadHeader(ReadOnlySpan<byte> bundleBytes)
    {
        if (bundleBytes.Length < 60)
        {
            throw new InvalidDataException($"Bundle 数据过短（{bundleBytes.Length} 字节），无法解析头部。");
        }

        int uncompSize = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.Slice(0, 4));
        int totalPayload = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.Slice(4, 4));
        int headPayload = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.Slice(8, 4));

        int encoder = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.Slice(12, 4));
        int chunkedFlag = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.Slice(16, 4));
        long uncompSize64 = BinaryPrimitives.ReadInt64LittleEndian(bundleBytes.Slice(20, 8));
        long totalPayload64 = BinaryPrimitives.ReadInt64LittleEndian(bundleBytes.Slice(28, 8));
        int chunkCount = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.Slice(36, 4));
        int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.Slice(40, 4));

        if (chunkCount < 0 || chunkSize <= 0)
        {
            throw new InvalidDataException($"Bundle 头字段异常: chunkCount={chunkCount}, chunkSize={chunkSize}");
        }

        int sizesOffset = 60;
        int dataOffset = 12 + headPayload;
        if (headPayload < 48 + chunkCount * 4 || bundleBytes.Length < dataOffset)
        {
            throw new InvalidDataException($"Bundle 头长度与块数量不匹配: headPayload={headPayload}, chunkCount={chunkCount}, totalLen={bundleBytes.Length}");
        }

        int[] chunkSizes = new int[chunkCount];
        for (int i = 0; i < chunkCount; i++)
        {
            chunkSizes[i] = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.Slice(sizesOffset + i * 4, 4));
            if (chunkSizes[i] < 0)
            {
                throw new InvalidDataException($"Bundle 第 {i} 个 Chunk 压缩长度为负: {chunkSizes[i]}");
            }
        }

        return new BundleHeader
        {
            UncompressedSize = uncompSize,
            TotalPayloadSize = totalPayload,
            HeadPayloadSize = headPayload,
            Encoder = encoder,
            ChunkedFlag = chunkedFlag,
            UncompressedSize64 = uncompSize64,
            TotalPayloadSize64 = totalPayload64,
            ChunkCount = chunkCount,
            ChunkSize = chunkSize,
            ChunkCompressedSizes = chunkSizes,
            DataOffset = dataOffset
        };
    }

    public static byte[] DecompressAll(ReadOnlySpan<byte> bundleBytes)
    {
        BundleHeader hdr = ReadHeader(bundleBytes);
        long totalUncomp = hdr.UncompressedSize64 > 0 ? hdr.UncompressedSize64 : hdr.UncompressedSize;
        if (totalUncomp == 0)
        {
            return [];
        }
        if (totalUncomp < 0 || totalUncomp > int.MaxValue)
        {
            throw new InvalidDataException($"不支持的 Bundle 未压缩体积: {totalUncomp}");
        }

        byte[] output = new byte[(int)totalUncomp];
        int srcPos = hdr.DataOffset;
        int dstPos = 0;

        for (int i = 0; i < hdr.ChunkCount; i++)
        {
            int compLen = hdr.ChunkCompressedSizes[i];
            int uncompLen = Math.Min(hdr.ChunkSize, (int)totalUncomp - dstPos);
            if (uncompLen <= 0)
            {
                break;
            }
            if (srcPos + compLen > bundleBytes.Length)
            {
                throw new InvalidDataException($"Bundle 第 {i} 个 Chunk 越界（需要 {srcPos + compLen}，总长 {bundleBytes.Length}）。");
            }

            OodleCodec.DecompressChunk(
                bundleBytes.Slice(srcPos, compLen),
                output.AsSpan(dstPos, uncompLen));

            srcPos += compLen;
            dstPos += uncompLen;
        }

        return output;
    }

    public static byte[] DecompressRange(ReadOnlySpan<byte> bundleBytes, int offset, int size)
    {
        if (size <= 0)
        {
            return [];
        }

        BundleHeader hdr = ReadHeader(bundleBytes);
        long totalUncomp = hdr.UncompressedSize64 > 0 ? hdr.UncompressedSize64 : hdr.UncompressedSize;
        if (offset < 0 || (long)offset + size > totalUncomp)
        {
            throw new ArgumentOutOfRangeException(
                nameof(offset),
                $"请求区间 [{offset}, {offset + size}) 超出 Bundle 未压缩体积 {totalUncomp}。");
        }

        int firstChunk = offset / hdr.ChunkSize;
        int lastChunk = (offset + size - 1) / hdr.ChunkSize;

        int srcPos = hdr.DataOffset;
        for (int i = 0; i < firstChunk; i++)
        {
            srcPos += hdr.ChunkCompressedSizes[i];
        }

        byte[] result = new byte[size];
        byte[] chunkBuf = new byte[hdr.ChunkSize];
        int written = 0;

        for (int c = firstChunk; c <= lastChunk; c++)
        {
            int compLen = hdr.ChunkCompressedSizes[c];
            int chunkUncompStart = c * hdr.ChunkSize;
            int chunkUncompLen = (int)Math.Min(hdr.ChunkSize, totalUncomp - chunkUncompStart);

            if (srcPos + compLen > bundleBytes.Length)
            {
                throw new InvalidDataException($"Bundle 第 {c} 个 Chunk 越界。");
            }

            OodleCodec.DecompressChunk(
                bundleBytes.Slice(srcPos, compLen),
                chunkBuf.AsSpan(0, chunkUncompLen));

            int sliceStart = c == firstChunk ? offset - chunkUncompStart : 0;
            int sliceLen = Math.Min(chunkUncompLen - sliceStart, size - written);
            chunkBuf.AsSpan(sliceStart, sliceLen).CopyTo(result.AsSpan(written, sliceLen));

            written += sliceLen;
            srcPos += compLen;
        }

        return result;
    }

    public static void ExtractRanges(
        ReadOnlySpan<byte> bundleBytes,
        IReadOnlyList<(int Offset, int Size, int RequestIndex)> requests,
        Action<int, byte[]> onExtracted)
    {
        if (requests.Count == 0)
        {
            return;
        }

        BundleHeader hdr = ReadHeader(bundleBytes);
        long totalUncomp = hdr.UncompressedSize64 > 0 ? hdr.UncompressedSize64 : hdr.UncompressedSize;

        int[] chunkSrcOffsets = new int[hdr.ChunkCount];
        int pos = hdr.DataOffset;
        for (int i = 0; i < hdr.ChunkCount; i++)
        {
            chunkSrcOffsets[i] = pos;
            pos += hdr.ChunkCompressedSizes[i];
        }

        Dictionary<int, byte[]> chunkCache = new();

        foreach ((int offset, int size, int reqIdx) in requests)
        {
            if (size <= 0)
            {
                onExtracted(reqIdx, []);
                continue;
            }

            int firstChunk = offset / hdr.ChunkSize;
            int lastChunk = (offset + size - 1) / hdr.ChunkSize;

            byte[] result = new byte[size];
            int written = 0;
            for (int c = firstChunk; c <= lastChunk; c++)
            {
                if (!chunkCache.TryGetValue(c, out byte[]? chunk))
                {
                    int compLen = hdr.ChunkCompressedSizes[c];
                    int srcOff = chunkSrcOffsets[c];
                    int uncompLen = (int)Math.Min(hdr.ChunkSize, totalUncomp - (long)c * hdr.ChunkSize);
                    chunk = new byte[uncompLen];
                    OodleCodec.DecompressChunk(bundleBytes.Slice(srcOff, compLen), chunk);
                    chunkCache[c] = chunk;
                }
                int chunkStart = c * hdr.ChunkSize;
                int sliceStart = c == firstChunk ? offset - chunkStart : 0;
                int sliceLen = Math.Min(chunk.Length - sliceStart, size - written);
                chunk.AsSpan(sliceStart, sliceLen).CopyTo(result.AsSpan(written, sliceLen));
                written += sliceLen;
            }

            onExtracted(reqIdx, result);
        }
    }

    public static byte[] Compress(ReadOnlySpan<byte> payload, int chunkSize = BundleHeader.DefaultChunkSize)
    {
        int chunkCount = payload.Length == 0 ? 1 : (payload.Length + chunkSize - 1) / chunkSize;
        byte[][] compressedChunks = new byte[chunkCount][];
        int totalCompSize = 0;
        int encoder = OodleCodec.CompressorMermaid;

        if (payload.Length == 0)
        {
            compressedChunks[0] = [];
        }
        else
        {
            for (int i = 0; i < chunkCount; i++)
            {
                int off = i * chunkSize;
                int len = Math.Min(chunkSize, payload.Length - off);
                byte[] chunk = OodleCodec.CompressChunk(payload.Slice(off, len), out encoder);
                compressedChunks[i] = chunk;
                totalCompSize += chunk.Length;
            }
        }

        int headSize = 48 + chunkCount * 4;
        byte[] output = new byte[12 + headSize + totalCompSize];
        Span<byte> span = output;

        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(0, 4), payload.Length);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4, 4), totalCompSize);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(8, 4), headSize);

        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(12, 4), encoder);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(16, 4), 1);
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(20, 8), payload.Length);
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(28, 8), totalCompSize);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(36, 4), chunkCount);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(40, 4), chunkSize);

        int sizeCursor = 60;
        for (int i = 0; i < chunkCount; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(sizeCursor, 4), compressedChunks[i].Length);
            sizeCursor += 4;
        }

        int dataCursor = 12 + headSize;
        for (int i = 0; i < chunkCount; i++)
        {
            byte[] c = compressedChunks[i];
            if (c.Length > 0)
            {
                c.CopyTo(span.Slice(dataCursor, c.Length));
                dataCursor += c.Length;
            }
        }

        return output;
    }
}
