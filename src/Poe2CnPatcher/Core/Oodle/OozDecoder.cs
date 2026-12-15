using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Poe2CnPatcher.Core.Bundles;

[StructLayout(LayoutKind.Sequential)]
internal struct OozHeader
{
    public int DecoderType;
    public bool RestartDecoder;
    public bool Uncompressed;
    public bool UseChecksums;
}

[StructLayout(LayoutKind.Sequential)]
internal struct OozQuantumHeader
{
    public uint CompressedSize;
    public uint Checksum;
    public byte Flag1;
    public byte Flag2;
    public uint WholeMatchDistance;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct KrakenLzTable
{
    public byte* CmdStream;
    public int CmdStreamSize;
    public int* OffsStream;
    public int OffsStreamSize;
    public byte* LitStream;
    public int LitStreamSize;
    public int* LenStream;
    public int LenStreamSize;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct MermaidLzTable
{
    public byte* CmdStream;
    public byte* CmdStreamEnd;
    public byte* LengthStream;
    public byte* LitStream;
    public byte* LitStreamEnd;
    public ushort* Off16Stream;
    public ushort* Off16StreamEnd;
    public uint* Off32Stream;
    public uint* Off32StreamEnd;
    public uint* Off32Stream1;
    public uint* Off32Stream2;
    public uint Off32Size1;
    public uint Off32Size2;
    public uint CmdStream2Offs;
    public uint CmdStream2OffsEnd;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct LeviathanLzTable
{
    public int* OffsStream;
    public int OffsStreamSize;
    public int* LenStream;
    public int LenStreamSize;
    public fixed ulong LitStreamPtrs[16];
    public fixed int LitStreamSizes[16];
    public int LitStreamTotal;
    public fixed ulong MultiCmdPtrs[8];
    public fixed ulong MultiCmdEnds[8];
    public byte* CmdStream;
    public int CmdStreamSize;
}

internal unsafe interface ILeviathanMode
{
    bool CopyLiterals(uint cmd, ref byte* dst, ref int* lenStream, byte* matchZoneEnd, nint lastOffset);
    void CopyFinalLiterals(uint finalLen, ref byte* dst, nint lastOffset);
}

public static unsafe class OozDecoder
{
    private const int ScratchSize = 0x6C000;
    private const int SrcPadding = 16;
    private const int DstPadding = 128;

    public static int Decompress(ReadOnlySpan<byte> compressed, Span<byte> destination)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        if (compressed.IsEmpty)
        {
            return -1;
        }

        byte[] srcBuf = ArrayPool<byte>.Shared.Rent(compressed.Length + SrcPadding * 2);
        byte[] dstBuf = ArrayPool<byte>.Shared.Rent(destination.Length + DstPadding);
        byte[] scratchBuf = ArrayPool<byte>.Shared.Rent(ScratchSize + 256);

        try
        {
            srcBuf.AsSpan(0, SrcPadding).Clear();
            compressed.CopyTo(srcBuf.AsSpan(SrcPadding));
            srcBuf.AsSpan(SrcPadding + compressed.Length, SrcPadding).Clear();
            dstBuf.AsSpan(destination.Length, DstPadding).Clear();

            fixed (byte* srcBase = &srcBuf[SrcPadding])
            fixed (byte* dstBase = dstBuf)
            fixed (byte* scratchBase = scratchBuf)
            {
                int result = DecompressCore(
                    srcBase,
                    compressed.Length,
                    dstBase,
                    destination.Length,
                    scratchBase,
                    ScratchSize);

                if (result != destination.Length)
                {
                    return -1;
                }

                dstBuf.AsSpan(0, destination.Length).CopyTo(destination);
                return result;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(srcBuf);
            ArrayPool<byte>.Shared.Return(dstBuf);
            ArrayPool<byte>.Shared.Return(scratchBuf);
        }
    }

    private static int DecompressCore(
        byte* src,
        int srcLen,
        byte* dst,
        int dstLen,
        byte* scratch,
        int scratchSize)
    {
        OozHeader hdr = default;
        int offset = 0;

        while (dstLen != 0)
        {
            if (!DecodeStep(ref hdr, scratch, scratchSize, dst, offset, dstLen, src, srcLen, out int srcUsed, out int dstUsed))
            {
                return -1;
            }
            if (srcUsed <= 0)
            {
                return -1;
            }
            src += srcUsed;
            srcLen -= srcUsed;
            dstLen -= dstUsed;
            offset += dstUsed;
        }

        return srcLen == 0 ? offset : -1;
    }

    private static byte* ParseHeader(ref OozHeader hdr, byte* p, byte* srcEnd)
    {
        if (srcEnd - p < 2)
        {
            return null;
        }

        int b = p[0];
        if ((b & 0xF) != 0xC)
        {
            return null;
        }
        if (((b >> 4) & 3) != 0)
        {
            return null;
        }

        hdr.RestartDecoder = ((b >> 7) & 1) != 0;
        hdr.Uncompressed = ((b >> 6) & 1) != 0;

        b = p[1];
        hdr.DecoderType = b & 0x7F;
        hdr.UseChecksums = (b >> 7) != 0;

        if (hdr.DecoderType != 6 && hdr.DecoderType != 10 && hdr.DecoderType != 12)
        {
            return null;
        }

        return p + 2;
    }

    private static byte* ParseWholeMatchInfo(byte* p, byte* srcEnd, out uint dist)
    {
        dist = 0;
        if (srcEnd - p < 2)
        {
            return null;
        }

        uint v = BinaryPrimitives.ReverseEndianness(*(ushort*)p);
        if (v < 0x8000u)
        {
            uint x = 0;
            int pos = 0;
            uint b;
            for (;;)
            {
                if (srcEnd - p < 3)
                {
                    return null;
                }
                b = p[2];
                p += 1;
                if ((b & 0x80u) != 0)
                {
                    break;
                }
                x += (b + 0x80u) << pos;
                pos += 7;
            }
            x += (b - 128u) << pos;
            dist = 0x8000u + v + (x << 15) + 1u;
            return p + 2;
        }

        dist = v - 0x8000u + 1u;
        return p + 2;
    }

    private static byte* ParseQuantumHeader(ref OozQuantumHeader qhdr, byte* p, byte* srcEnd, bool useChecksum, int rawLen)
    {
        if (srcEnd - p < 3)
        {
            return null;
        }

        uint v = ((uint)p[0] << 16) | ((uint)p[1] << 8) | p[2];
        uint size = v & 0x3FFFFu;
        if (size != 0x3FFFFu)
        {
            qhdr.CompressedSize = size + 1u;
            qhdr.Flag1 = (byte)((v >> 18) & 1u);
            qhdr.Flag2 = (byte)((v >> 19) & 1u);
            qhdr.WholeMatchDistance = 0;
            if (useChecksum)
            {
                if (srcEnd - p < 6)
                {
                    return null;
                }
                qhdr.Checksum = ((uint)p[3] << 16) | ((uint)p[4] << 8) | p[5];
                return p + 6;
            }
            return p + 3;
        }

        v >>= 18;
        if (v == 0)
        {
            qhdr.CompressedSize = 0;
            return ParseWholeMatchInfo(p + 3, srcEnd, out qhdr.WholeMatchDistance);
        }
        if (v == 1)
        {
            if (srcEnd - p < 4)
            {
                return null;
            }
            qhdr.Checksum = p[3];
            qhdr.CompressedSize = 0;
            qhdr.WholeMatchDistance = 0;
            return p + 4;
        }
        if (v == 2)
        {
            qhdr.CompressedSize = (uint)rawLen;
            qhdr.WholeMatchDistance = 0;
            return p + 3;
        }

        return null;
    }

    private static void CopyWholeMatch(byte* dst, uint offset, int length)
    {
        int i = 0;
        byte* src = dst - offset;
        if (offset >= 8)
        {
            for (; i + 8 <= length; i += 8)
            {
                *(ulong*)(dst + i) = *(ulong*)(src + i);
            }
        }
        for (; i < length; i++)
        {
            dst[i] = src[i];
        }
    }

    private static bool DecodeStep(
        ref OozHeader hdr,
        byte* scratch,
        int scratchSize,
        byte* dstStart,
        int offset,
        int dstBytesLeftIn,
        byte* src,
        int srcBytesLeft,
        out int srcUsed,
        out int dstUsed)
    {
        srcUsed = 0;
        dstUsed = 0;
        byte* srcIn = src;
        byte* srcEnd = src + srcBytesLeft;

        if ((offset & 0x3FFFF) == 0)
        {
            src = ParseHeader(ref hdr, src, srcEnd);
            if (src == null)
            {
                return false;
            }
        }

        int dstBytesLeft = Math.Min(0x40000, dstBytesLeftIn);

        if (hdr.Uncompressed)
        {
            if (srcEnd - src < dstBytesLeft)
            {
                return false;
            }
            Buffer.MemoryCopy(src, dstStart + offset, dstBytesLeft, dstBytesLeft);
            srcUsed = (int)(src - srcIn) + dstBytesLeft;
            dstUsed = dstBytesLeft;
            return true;
        }

        OozQuantumHeader qhdr = default;
        src = ParseQuantumHeader(ref qhdr, src, srcEnd, hdr.UseChecksums, dstBytesLeft);
        if (src == null || src > srcEnd)
        {
            return false;
        }

        if ((nuint)(srcEnd - src) < qhdr.CompressedSize)
        {
            return false;
        }

        if (qhdr.CompressedSize > (uint)dstBytesLeft)
        {
            return false;
        }

        if (qhdr.CompressedSize == 0)
        {
            if (qhdr.WholeMatchDistance != 0)
            {
                if (qhdr.WholeMatchDistance > (uint)offset)
                {
                    return false;
                }
                CopyWholeMatch(dstStart + offset, qhdr.WholeMatchDistance, dstBytesLeft);
            }
            else
            {
                new Span<byte>(dstStart + offset, dstBytesLeft).Fill((byte)qhdr.Checksum);
            }
            srcUsed = (int)(src - srcIn);
            dstUsed = dstBytesLeft;
            return true;
        }

        if (qhdr.CompressedSize == (uint)dstBytesLeft)
        {
            Buffer.MemoryCopy(src, dstStart + offset, dstBytesLeft, dstBytesLeft);
            srcUsed = (int)(src - srcIn) + dstBytesLeft;
            dstUsed = dstBytesLeft;
            return true;
        }

        int n = hdr.DecoderType switch
        {
            6 => KrakenDecodeQuantum(dstStart + offset, dstStart + offset + dstBytesLeft, dstStart, src, src + qhdr.CompressedSize, scratch, scratch + scratchSize),
            10 => MermaidDecodeQuantum(dstStart + offset, dstStart + offset + dstBytesLeft, dstStart, src, src + qhdr.CompressedSize, scratch, scratch + scratchSize),
            12 => LeviathanDecodeQuantum(dstStart + offset, dstStart + offset + dstBytesLeft, dstStart, src, src + qhdr.CompressedSize, scratch, scratch + scratchSize),
            _ => -1
        };

        if (n != (int)qhdr.CompressedSize)
        {
            return false;
        }

        srcUsed = (int)(src - srcIn) + n;
        dstUsed = dstBytesLeft;
        return true;
    }

    #region Kraken

    private static void CombineScaledOffsetArrays(int* offsStream, int offsStreamSize, int scale, byte* lowBits)
    {
        for (int i = 0; i < offsStreamSize; i++)
        {
            offsStream[i] = scale * offsStream[i] - lowBits[i];
        }
    }

    private static bool KrakenUnpackOffsets(
        byte* src,
        byte* srcEnd,
        byte* packedOffsStream,
        byte* packedOffsStreamExtra,
        int packedOffsStreamSize,
        int multiDistScale,
        byte* packedLitLenStream,
        int packedLitLenStreamSize,
        int* offsStream,
        int* lenStream,
        bool excessFlag)
    {
        OozBitReader bitsA = new()
        {
            BitPos = 24,
            Bits = 0,
            P = src,
            PEnd = srcEnd
        };
        bitsA.Refill();

        OozBitReader bitsB = new()
        {
            BitPos = 24,
            Bits = 0,
            P = srcEnd,
            PEnd = src
        };
        bitsB.RefillBackwards();

        int u32LenStreamSize = 0;
        if (!excessFlag)
        {
            if (bitsB.Bits < 0x2000u)
            {
                return false;
            }
            int n = OozBitOps.CountLeadingZeros(bitsB.Bits);
            bitsB.BitPos += n;
            bitsB.Bits <<= n;
            bitsB.RefillBackwards();
            n++;
            u32LenStreamSize = (int)(bitsB.Bits >> (32 - n)) - 1;
            bitsB.BitPos += n;
            bitsB.Bits <<= n;
            bitsB.RefillBackwards();
        }

        if (multiDistScale == 0)
        {
            byte* packedEnd = packedOffsStream + packedOffsStreamSize;
            while (packedOffsStream != packedEnd)
            {
                *offsStream++ = -(int)bitsA.ReadDistance(*packedOffsStream++);
                if (packedOffsStream == packedEnd)
                {
                    break;
                }
                *offsStream++ = -(int)bitsB.ReadDistanceB(*packedOffsStream++);
            }
        }
        else
        {
            int* offsStreamOrg = offsStream;
            byte* packedEnd = packedOffsStream + packedOffsStreamSize;
            while (packedOffsStream != packedEnd)
            {
                uint cmd = *packedOffsStream++;
                if ((cmd >> 3) > 26)
                {
                    return false;
                }
                uint offs = ((8u + (cmd & 7u)) << (int)(cmd >> 3)) | bitsA.ReadMoreThan24Bits((int)(cmd >> 3));
                *offsStream++ = 8 - (int)offs;
                if (packedOffsStream == packedEnd)
                {
                    break;
                }
                cmd = *packedOffsStream++;
                if ((cmd >> 3) > 26)
                {
                    return false;
                }
                offs = ((8u + (cmd & 7u)) << (int)(cmd >> 3)) | bitsB.ReadMoreThan24BitsB((int)(cmd >> 3));
                *offsStream++ = 8 - (int)offs;
            }
            if (multiDistScale != 1)
            {
                CombineScaledOffsetArrays(offsStreamOrg, (int)(offsStream - offsStreamOrg), multiDistScale, packedOffsStreamExtra);
            }
        }

        if (u32LenStreamSize < 0 || u32LenStreamSize > 512)
        {
            return false;
        }

        uint* u32LenStreamBuf = stackalloc uint[512];
        int i;
        for (i = 0; i + 1 < u32LenStreamSize; i += 2)
        {
            if (!bitsA.ReadLength(out u32LenStreamBuf[i]))
            {
                return false;
            }
            if (!bitsB.ReadLengthB(out u32LenStreamBuf[i + 1]))
            {
                return false;
            }
        }
        if (i < u32LenStreamSize)
        {
            if (!bitsA.ReadLength(out u32LenStreamBuf[i]))
            {
                return false;
            }
        }

        bitsA.P -= (24 - bitsA.BitPos) >> 3;
        bitsB.P += (24 - bitsB.BitPos) >> 3;
        if (bitsA.P != bitsB.P)
        {
            return false;
        }

        uint* u32Ptr = u32LenStreamBuf;
        uint* u32End = u32LenStreamBuf + u32LenStreamSize;
        for (i = 0; i < packedLitLenStreamSize; i++)
        {
            uint v = packedLitLenStream[i];
            if (v == 255)
            {
                if (u32Ptr >= u32End)
                {
                    return false;
                }
                v = *u32Ptr++ + 255u;
            }
            lenStream[i] = (int)(v + 3u);
        }

        return u32Ptr == u32End;
    }

    private static bool KrakenReadLzTable(
        int mode,
        byte* src,
        byte* srcEnd,
        byte* dst,
        int dstSize,
        long offset,
        byte* scratch,
        byte* scratchEnd,
        KrakenLzTable* lztable)
    {
        if (mode > 1 || srcEnd - src < 13)
        {
            return false;
        }

        if (offset == 0)
        {
            OozBitOps.Copy64(dst, src);
            dst += 8;
            src += 8;
        }

        if ((*src & 0x80) != 0)
        {
            return false;
        }

        bool forceCopy = dst <= srcEnd && src <= dst + dstSize;

        byte* outPtr = scratch;
        int n = OozEntropy.DecodeBytes(ref outPtr, src, srcEnd, out int decodeCount, Math.Min(scratchEnd - scratch, dstSize), forceCopy, scratch, scratchEnd);
        if (n < 0) return false;
        src += n;
        lztable->LitStream = outPtr;
        lztable->LitStreamSize = decodeCount;
        scratch += decodeCount;

        outPtr = scratch;
        n = OozEntropy.DecodeBytes(ref outPtr, src, srcEnd, out decodeCount, Math.Min(scratchEnd - scratch, dstSize), forceCopy, scratch, scratchEnd);
        if (n < 0) return false;
        src += n;
        lztable->CmdStream = outPtr;
        lztable->CmdStreamSize = decodeCount;
        scratch += decodeCount;

        if (srcEnd - src < 3) return false;

        int offsScaling = 0;
        byte* packedOffsStreamExtra = null;
        byte* packedOffsStream;

        if ((src[0] & 0x80) != 0)
        {
            offsScaling = src[0] - 127;
            src++;

            packedOffsStream = scratch;
            n = OozEntropy.DecodeBytes(ref packedOffsStream, src, srcEnd, out lztable->OffsStreamSize, Math.Min(scratchEnd - scratch, lztable->CmdStreamSize), false, scratch, scratchEnd);
            if (n < 0) return false;
            src += n;
            scratch += lztable->OffsStreamSize;

            if (offsScaling != 1)
            {
                packedOffsStreamExtra = scratch;
                n = OozEntropy.DecodeBytes(ref packedOffsStreamExtra, src, srcEnd, out decodeCount, Math.Min(scratchEnd - scratch, lztable->OffsStreamSize), false, scratch, scratchEnd);
                if (n < 0 || decodeCount != lztable->OffsStreamSize) return false;
                src += n;
                scratch += decodeCount;
            }
        }
        else
        {
            packedOffsStream = scratch;
            n = OozEntropy.DecodeBytes(ref packedOffsStream, src, srcEnd, out lztable->OffsStreamSize, Math.Min(scratchEnd - scratch, lztable->CmdStreamSize), false, scratch, scratchEnd);
            if (n < 0) return false;
            src += n;
            scratch += lztable->OffsStreamSize;
        }

        byte* packedLenStream = scratch;
        n = OozEntropy.DecodeBytes(ref packedLenStream, src, srcEnd, out lztable->LenStreamSize, Math.Min(scratchEnd - scratch, dstSize >> 2), false, scratch, scratchEnd);
        if (n < 0) return false;
        src += n;
        scratch += lztable->LenStreamSize;

        scratch = OozBitOps.AlignPointer(scratch, 16);
        lztable->OffsStream = (int*)scratch;
        scratch += (nint)lztable->OffsStreamSize * 4;

        scratch = OozBitOps.AlignPointer(scratch, 16);
        lztable->LenStream = (int*)scratch;
        scratch += (nint)lztable->LenStreamSize * 4;

        if (scratch + 64 > scratchEnd)
        {
            return false;
        }

        return KrakenUnpackOffsets(
            src, srcEnd,
            packedOffsStream, packedOffsStreamExtra, lztable->OffsStreamSize, offsScaling,
            packedLenStream, lztable->LenStreamSize,
            lztable->OffsStream, lztable->LenStream,
            excessFlag: false);
    }

    private static bool KrakenProcessLzRunsType0(KrakenLzTable* lzt, byte* dst, byte* dstEnd, byte* dstStart)
    {
        byte* cmdStream = lzt->CmdStream;
        byte* cmdStreamEnd = cmdStream + lzt->CmdStreamSize;
        int* lenStream = lzt->LenStream;
        int* lenStreamEnd = lenStream + lzt->LenStreamSize;
        byte* litStream = lzt->LitStream;
        byte* litStreamEnd = litStream + lzt->LitStreamSize;
        int* offsStream = lzt->OffsStream;
        int* offsStreamEnd = offsStream + lzt->OffsStreamSize;

        int* recentOffs = stackalloc int[7];
        recentOffs[3] = -8;
        recentOffs[4] = -8;
        recentOffs[5] = -8;
        int lastOffset = -8;

        while (cmdStream < cmdStreamEnd)
        {
            uint f = *cmdStream++;
            uint litlen = f & 3u;
            uint offsIndex = f >> 6;
            uint matchlen = (f >> 2) & 0xFu;

            if (litlen == 3)
            {
                litlen = (uint)*lenStream++;
            }
            recentOffs[6] = *offsStream;

            OozBitOps.Copy64Add(dst, litStream, dst + lastOffset);
            if (litlen > 8)
            {
                OozBitOps.Copy64Add(dst + 8, litStream + 8, dst + lastOffset + 8);
                if (litlen > 16)
                {
                    OozBitOps.Copy64Add(dst + 16, litStream + 16, dst + lastOffset + 16);
                    if (litlen > 24)
                    {
                        do
                        {
                            OozBitOps.Copy64Add(dst + 24, litStream + 24, dst + lastOffset + 24);
                            litlen -= 8;
                            dst += 8;
                            litStream += 8;
                        }
                        while (litlen > 24);
                    }
                }
            }
            dst += litlen;
            litStream += litlen;

            int offset = recentOffs[offsIndex + 3];
            recentOffs[offsIndex + 3] = recentOffs[offsIndex + 2];
            recentOffs[offsIndex + 2] = recentOffs[offsIndex + 1];
            recentOffs[offsIndex + 1] = recentOffs[offsIndex + 0];
            recentOffs[3] = offset;
            lastOffset = offset;

            if (offsIndex == 3)
            {
                offsStream++;
            }

            if ((nuint)(nint)offset < (nuint)(dstStart - dst))
            {
                return false;
            }

            byte* copyfrom = dst + offset;
            if (matchlen != 15)
            {
                OozBitOps.Copy64(dst, copyfrom);
                OozBitOps.Copy64(dst + 8, copyfrom + 8);
                dst += matchlen + 2;
            }
            else
            {
                matchlen = (uint)(14 + *lenStream++);
                if (matchlen > (nuint)(dstEnd - dst))
                {
                    return false;
                }
                OozBitOps.Copy64(dst, copyfrom);
                OozBitOps.Copy64(dst + 8, copyfrom + 8);
                OozBitOps.Copy64(dst + 16, copyfrom + 16);
                do
                {
                    OozBitOps.Copy64(dst + 24, copyfrom + 24);
                    matchlen -= 8;
                    dst += 8;
                    copyfrom += 8;
                }
                while (matchlen > 24);
                dst += matchlen;
            }
        }

        if (offsStream != offsStreamEnd || lenStream != lenStreamEnd)
        {
            return false;
        }

        long finalLen = dstEnd - dst;
        if (finalLen != litStreamEnd - litStream)
        {
            return false;
        }

        while (finalLen >= 8)
        {
            OozBitOps.Copy64Add(dst, litStream, dst + lastOffset);
            dst += 8;
            litStream += 8;
            finalLen -= 8;
        }
        while (finalLen > 0)
        {
            *dst = (byte)(*litStream++ + dst[lastOffset]);
            dst++;
            finalLen--;
        }
        return true;
    }

    private static bool KrakenProcessLzRunsType1(KrakenLzTable* lzt, byte* dst, byte* dstEnd, byte* dstStart)
    {
        byte* cmdStream = lzt->CmdStream;
        byte* cmdStreamEnd = cmdStream + lzt->CmdStreamSize;
        int* lenStream = lzt->LenStream;
        int* lenStreamEnd = lenStream + lzt->LenStreamSize;
        byte* litStream = lzt->LitStream;
        byte* litStreamEnd = litStream + lzt->LitStreamSize;
        int* offsStream = lzt->OffsStream;
        int* offsStreamEnd = offsStream + lzt->OffsStreamSize;

        int* recentOffs = stackalloc int[7];
        recentOffs[3] = -8;
        recentOffs[4] = -8;
        recentOffs[5] = -8;

        while (cmdStream < cmdStreamEnd)
        {
            uint f = *cmdStream++;
            uint litlen = f & 3u;
            uint offsIndex = f >> 6;
            uint matchlen = (f >> 2) & 0xFu;

            if (litlen == 3)
            {
                litlen = (uint)*lenStream++;
            }
            recentOffs[6] = *offsStream;

            OozBitOps.Copy64(dst, litStream);
            if (litlen > 8)
            {
                OozBitOps.Copy64(dst + 8, litStream + 8);
                if (litlen > 16)
                {
                    OozBitOps.Copy64(dst + 16, litStream + 16);
                    if (litlen > 24)
                    {
                        do
                        {
                            OozBitOps.Copy64(dst + 24, litStream + 24);
                            litlen -= 8;
                            dst += 8;
                            litStream += 8;
                        }
                        while (litlen > 24);
                    }
                }
            }
            dst += litlen;
            litStream += litlen;

            int offset = recentOffs[offsIndex + 3];
            recentOffs[offsIndex + 3] = recentOffs[offsIndex + 2];
            recentOffs[offsIndex + 2] = recentOffs[offsIndex + 1];
            recentOffs[offsIndex + 1] = recentOffs[offsIndex + 0];
            recentOffs[3] = offset;

            if (offsIndex == 3)
            {
                offsStream++;
            }

            if ((nuint)(nint)offset < (nuint)(dstStart - dst))
            {
                return false;
            }

            byte* copyfrom = dst + offset;
            if (matchlen != 15)
            {
                OozBitOps.Copy64(dst, copyfrom);
                OozBitOps.Copy64(dst + 8, copyfrom + 8);
                dst += matchlen + 2;
            }
            else
            {
                matchlen = (uint)(14 + *lenStream++);
                if (matchlen > (nuint)(dstEnd - dst))
                {
                    return false;
                }
                OozBitOps.Copy64(dst, copyfrom);
                OozBitOps.Copy64(dst + 8, copyfrom + 8);
                OozBitOps.Copy64(dst + 16, copyfrom + 16);
                do
                {
                    OozBitOps.Copy64(dst + 24, copyfrom + 24);
                    matchlen -= 8;
                    dst += 8;
                    copyfrom += 8;
                }
                while (matchlen > 24);
                dst += matchlen;
            }
        }

        if (offsStream != offsStreamEnd || lenStream != lenStreamEnd)
        {
            return false;
        }

        long finalLen = dstEnd - dst;
        if (finalLen != litStreamEnd - litStream)
        {
            return false;
        }

        while (finalLen >= 64)
        {
            OozBitOps.Copy64Bytes(dst, litStream);
            dst += 64;
            litStream += 64;
            finalLen -= 64;
        }
        while (finalLen >= 8)
        {
            OozBitOps.Copy64(dst, litStream);
            dst += 8;
            litStream += 8;
            finalLen -= 8;
        }
        while (finalLen > 0)
        {
            *dst++ = *litStream++;
            finalLen--;
        }
        return true;
    }

    private static int KrakenDecodeQuantum(
        byte* dst,
        byte* dstEnd,
        byte* dstStart,
        byte* src,
        byte* srcEnd,
        byte* scratch,
        byte* scratchEnd)
    {
        byte* srcIn = src;

        while (dstEnd - dst != 0)
        {
            int dstCount = (int)Math.Min(dstEnd - dst, 0x20000);
            if (srcEnd - src < 4)
            {
                return -1;
            }
            int chunkHdr = src[2] | (src[1] << 8) | (src[0] << 16);
            int srcUsed;

            if ((chunkHdr & 0x800000) == 0)
            {
                byte* outPtr = dst;
                srcUsed = OozEntropy.DecodeBytes(ref outPtr, src, srcEnd, out int writtenBytes, dstCount, forceMemmove: true, scratch, scratchEnd);
                if (srcUsed < 0 || writtenBytes != dstCount)
                {
                    return -1;
                }
            }
            else
            {
                src += 3;
                srcUsed = chunkHdr & 0x7FFFF;
                int mode = (chunkHdr >> 19) & 0xF;
                if (srcEnd - src < srcUsed)
                {
                    return -1;
                }
                if (srcUsed < dstCount)
                {
                    long scratchUsage = Math.Min(Math.Min(3L * dstCount + 32 + 0xd000, 0x6C000L), scratchEnd - scratch);
                    if (scratchUsage < sizeof(KrakenLzTable))
                    {
                        return -1;
                    }
                    KrakenLzTable* lzt = (KrakenLzTable*)scratch;
                    if (!KrakenReadLzTable(mode, src, src + srcUsed, dst, dstCount, dst - dstStart, scratch + sizeof(KrakenLzTable), scratch + scratchUsage, lzt))
                    {
                        return -1;
                    }
                    long off = dst - dstStart;
                    bool ok = mode switch
                    {
                        1 => KrakenProcessLzRunsType1(lzt, dst + (off == 0 ? 8 : 0), dst + dstCount, dstStart),
                        0 => KrakenProcessLzRunsType0(lzt, dst + (off == 0 ? 8 : 0), dst + dstCount, dstStart),
                        _ => false
                    };
                    if (!ok)
                    {
                        return -1;
                    }
                }
                else if (srcUsed > dstCount || mode != 0)
                {
                    return -1;
                }
                else
                {
                    Buffer.MemoryCopy(src, dst, dstCount, dstCount);
                }
            }

            src += srcUsed;
            dst += dstCount;
        }

        return (int)(src - srcIn);
    }

    #endregion

    #region Leviathan

    private static bool LeviathanReadLzTable(
        int chunkType,
        byte* src,
        byte* srcEnd,
        byte* dst,
        int dstSize,
        long offset,
        byte* scratch,
        byte* scratchEnd,
        LeviathanLzTable* lztable)
    {
        if (chunkType > 5 || srcEnd - src < 13)
        {
            return false;
        }

        if (offset == 0)
        {
            OozBitOps.Copy64(dst, src);
            dst += 8;
            src += 8;
        }

        int offsScaling = 0;
        byte* packedOffsStreamExtra = null;
        int offsStreamLimit = dstSize / 3;
        byte* packedOffsStream;
        int n;
        int decodeCount;

        if ((src[0] & 0x80) == 0)
        {
            packedOffsStream = scratch;
            n = OozEntropy.DecodeBytes(ref packedOffsStream, src, srcEnd, out lztable->OffsStreamSize, Math.Min(scratchEnd - scratch, offsStreamLimit), false, scratch, scratchEnd);
            if (n < 0) return false;
            src += n;
            scratch += lztable->OffsStreamSize;
        }
        else
        {
            offsScaling = src[0] - 127;
            src++;

            packedOffsStream = scratch;
            n = OozEntropy.DecodeBytes(ref packedOffsStream, src, srcEnd, out lztable->OffsStreamSize, Math.Min(scratchEnd - scratch, offsStreamLimit), false, scratch, scratchEnd);
            if (n < 0) return false;
            src += n;
            scratch += lztable->OffsStreamSize;

            if (offsScaling != 1)
            {
                packedOffsStreamExtra = scratch;
                n = OozEntropy.DecodeBytes(ref packedOffsStreamExtra, src, srcEnd, out decodeCount, Math.Min(scratchEnd - scratch, offsStreamLimit), false, scratch, scratchEnd);
                if (n < 0 || decodeCount != lztable->OffsStreamSize) return false;
                src += n;
                scratch += decodeCount;
            }
        }

        byte* packedLenStream = scratch;
        n = OozEntropy.DecodeBytes(ref packedLenStream, src, srcEnd, out lztable->LenStreamSize, Math.Min(scratchEnd - scratch, dstSize / 5), false, scratch, scratchEnd);
        if (n < 0) return false;
        src += n;
        scratch += lztable->LenStreamSize;

        scratch = OozBitOps.AlignPointer(scratch, 16);
        lztable->OffsStream = (int*)scratch;
        scratch += (nint)lztable->OffsStreamSize * 4;

        scratch = OozBitOps.AlignPointer(scratch, 16);
        lztable->LenStream = (int*)scratch;
        scratch += (nint)lztable->LenStreamSize * 4;

        if (scratch > scratchEnd)
        {
            return false;
        }

        if (chunkType <= 1)
        {
            byte* outPtr = scratch;
            n = OozEntropy.DecodeBytes(ref outPtr, src, srcEnd, out decodeCount, Math.Min(scratchEnd - scratch, dstSize), true, scratch, scratchEnd);
            if (n < 0) return false;
            src += n;
            lztable->LitStreamPtrs[0] = (ulong)outPtr;
            lztable->LitStreamSizes[0] = decodeCount;
        }
        else
        {
            int arrayCount = chunkType == 2 ? 2 : chunkType == 3 ? 4 : 16;
            byte** litPtrs = stackalloc byte*[16];
            int* litLens = stackalloc int[16];
            n = OozEntropy.DecodeMultiArray(src, srcEnd, scratch, scratchEnd, litPtrs, litLens, arrayCount, out decodeCount, true, scratch, scratchEnd);
            if (n < 0) return false;
            src += n;
            for (int i = 0; i < arrayCount; i++)
            {
                lztable->LitStreamPtrs[i] = (ulong)litPtrs[i];
                lztable->LitStreamSizes[i] = litLens[i];
            }
        }
        scratch += decodeCount;
        lztable->LitStreamTotal = decodeCount;

        if (src >= srcEnd)
        {
            return false;
        }

        if ((src[0] & 0x80) == 0)
        {
            byte* outPtr = scratch;
            n = OozEntropy.DecodeBytes(ref outPtr, src, srcEnd, out decodeCount, Math.Min(scratchEnd - scratch, dstSize), true, scratch, scratchEnd);
            if (n < 0) return false;
            src += n;
            lztable->CmdStream = outPtr;
            lztable->CmdStreamSize = decodeCount;
            scratch += decodeCount;
        }
        else
        {
            if (src[0] != 0x83)
            {
                return false;
            }
            src++;
            byte** multiPtrs = stackalloc byte*[8];
            int* multiLens = stackalloc int[8];
            n = OozEntropy.DecodeMultiArray(src, srcEnd, scratch, scratchEnd, multiPtrs, multiLens, 8, out decodeCount, true, scratch, scratchEnd);
            if (n < 0) return false;
            src += n;
            for (int i = 0; i < 8; i++)
            {
                lztable->MultiCmdPtrs[i] = (ulong)multiPtrs[i];
                lztable->MultiCmdEnds[i] = (ulong)(multiPtrs[i] + multiLens[i]);
            }
            lztable->CmdStream = null;
            lztable->CmdStreamSize = decodeCount;
            scratch += decodeCount;
        }

        if (dstSize > scratchEnd - scratch)
        {
            return false;
        }

        return KrakenUnpackOffsets(
            src, srcEnd,
            packedOffsStream, packedOffsStreamExtra, lztable->OffsStreamSize, offsScaling,
            packedLenStream, lztable->LenStreamSize,
            lztable->OffsStream, lztable->LenStream,
            excessFlag: false);
    }

    private struct LeviathanModeRaw(LeviathanLzTable* lzt) : ILeviathanMode
    {
        private byte* _litStream = (byte*)lzt->LitStreamPtrs[0];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool CopyLiterals(uint cmd, ref byte* dst, ref int* lenStream, byte* matchZoneEnd, nint lastOffset)
        {
            uint litlen = (cmd >> 3) & 3u;
            if (litlen == 3)
            {
                litlen = (uint)(*lenStream++ & 0xffffff);
            }
            OozBitOps.Copy64(dst, _litStream);
            if (litlen > 8)
            {
                OozBitOps.Copy64(dst + 8, _litStream + 8);
                if (litlen > 16)
                {
                    OozBitOps.Copy64(dst + 16, _litStream + 16);
                    if (litlen > 24)
                    {
                        if (matchZoneEnd < dst || litlen > (nuint)(matchZoneEnd - dst))
                        {
                            return false;
                        }
                        do
                        {
                            OozBitOps.Copy64(dst + 24, _litStream + 24);
                            litlen -= 8;
                            dst += 8;
                            _litStream += 8;
                        }
                        while (litlen > 24);
                    }
                }
            }
            dst += litlen;
            _litStream += litlen;
            return true;
        }

        public void CopyFinalLiterals(uint finalLen, ref byte* dst, nint lastOffset)
        {
            while (finalLen >= 64)
            {
                OozBitOps.Copy64Bytes(dst, _litStream);
                dst += 64;
                _litStream += 64;
                finalLen -= 64;
            }
            while (finalLen >= 8)
            {
                OozBitOps.Copy64(dst, _litStream);
                dst += 8;
                _litStream += 8;
                finalLen -= 8;
            }
            while (finalLen > 0)
            {
                *dst++ = *_litStream++;
                finalLen--;
            }
        }
    }

    private struct LeviathanModeSub(LeviathanLzTable* lzt) : ILeviathanMode
    {
        private byte* _litStream = (byte*)lzt->LitStreamPtrs[0];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool CopyLiterals(uint cmd, ref byte* dst, ref int* lenStream, byte* matchZoneEnd, nint lastOffset)
        {
            uint litlen = (cmd >> 3) & 3u;
            if (litlen == 3)
            {
                litlen = (uint)(*lenStream++ & 0xffffff);
            }
            OozBitOps.Copy64Add(dst, _litStream, dst + lastOffset);
            if (litlen > 8)
            {
                OozBitOps.Copy64Add(dst + 8, _litStream + 8, dst + lastOffset + 8);
                if (litlen > 16)
                {
                    OozBitOps.Copy64Add(dst + 16, _litStream + 16, dst + lastOffset + 16);
                    if (litlen > 24)
                    {
                        if (matchZoneEnd < dst || litlen > (nuint)(matchZoneEnd - dst))
                        {
                            return false;
                        }
                        do
                        {
                            OozBitOps.Copy64Add(dst + 24, _litStream + 24, dst + lastOffset + 24);
                            litlen -= 8;
                            dst += 8;
                            _litStream += 8;
                        }
                        while (litlen > 24);
                    }
                }
            }
            dst += litlen;
            _litStream += litlen;
            return true;
        }

        public void CopyFinalLiterals(uint finalLen, ref byte* dst, nint lastOffset)
        {
            while (finalLen >= 8)
            {
                OozBitOps.Copy64Add(dst, _litStream, dst + lastOffset);
                dst += 8;
                _litStream += 8;
                finalLen -= 8;
            }
            while (finalLen > 0)
            {
                *dst = (byte)(*_litStream++ + dst[lastOffset]);
                dst++;
                finalLen--;
            }
        }
    }

    private struct LeviathanModeLamSub(LeviathanLzTable* lzt) : ILeviathanMode
    {
        private byte* _litStream = (byte*)lzt->LitStreamPtrs[0];
        private byte* _lamLitStream = (byte*)lzt->LitStreamPtrs[1];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool CopyLiterals(uint cmd, ref byte* dst, ref int* lenStream, byte* matchZoneEnd, nint lastOffset)
        {
            uint litCmd = cmd & 0x18u;
            if (litCmd == 0)
            {
                return true;
            }

            uint litlen = litCmd >> 3;
            if (litlen == 3)
            {
                litlen = (uint)(*lenStream++ & 0xffffff);
            }
            if (litlen-- == 0)
            {
                return false;
            }

            *dst = (byte)(*_lamLitStream++ + dst[lastOffset]);
            dst++;

            OozBitOps.Copy64Add(dst, _litStream, dst + lastOffset);
            if (litlen > 8)
            {
                OozBitOps.Copy64Add(dst + 8, _litStream + 8, dst + lastOffset + 8);
                if (litlen > 16)
                {
                    OozBitOps.Copy64Add(dst + 16, _litStream + 16, dst + lastOffset + 16);
                    if (litlen > 24)
                    {
                        if (matchZoneEnd < dst || litlen > (nuint)(matchZoneEnd - dst))
                        {
                            return false;
                        }
                        do
                        {
                            OozBitOps.Copy64Add(dst + 24, _litStream + 24, dst + lastOffset + 24);
                            litlen -= 8;
                            dst += 8;
                            _litStream += 8;
                        }
                        while (litlen > 24);
                    }
                }
            }
            dst += litlen;
            _litStream += litlen;
            return true;
        }

        public void CopyFinalLiterals(uint finalLen, ref byte* dst, nint lastOffset)
        {
            *dst = (byte)(*_lamLitStream++ + dst[lastOffset]);
            dst++;
            finalLen--;

            while (finalLen >= 8)
            {
                OozBitOps.Copy64Add(dst, _litStream, dst + lastOffset);
                dst += 8;
                _litStream += 8;
                finalLen -= 8;
            }
            while (finalLen > 0)
            {
                *dst = (byte)(*_litStream++ + dst[lastOffset]);
                dst++;
                finalLen--;
            }
        }
    }

    private struct LeviathanModeSubAnd3 : ILeviathanMode
    {
        private readonly byte* _dstStart;
        private fixed ulong _streams[4];

        public LeviathanModeSubAnd3(LeviathanLzTable* lzt, byte* dstStart)
        {
            _dstStart = dstStart;
            for (int i = 0; i < 4; i++)
            {
                _streams[i] = lzt->LitStreamPtrs[i];
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool CopyLiterals(uint cmd, ref byte* dst, ref int* lenStream, byte* matchZoneEnd, nint lastOffset)
        {
            uint litCmd = cmd & 0x18u;
            if (litCmd == 0x18)
            {
                uint litlen = (uint)(*lenStream++ & 0xffffff);
                if (matchZoneEnd < dst || litlen > (nuint)(matchZoneEnd - dst))
                {
                    return false;
                }
                while (litlen != 0)
                {
                    int slot = (int)((nuint)(dst - _dstStart) & 3u);
                    byte* p = (byte*)_streams[slot];
                    *dst = (byte)(*p++ + dst[lastOffset]);
                    _streams[slot] = (ulong)p;
                    dst++;
                    litlen--;
                }
            }
            else if (litCmd != 0)
            {
                int slot = (int)((nuint)(dst - _dstStart) & 3u);
                byte* p = (byte*)_streams[slot];
                *dst = (byte)(*p++ + dst[lastOffset]);
                _streams[slot] = (ulong)p;
                dst++;
                if (litCmd == 0x10)
                {
                    slot = (int)((nuint)(dst - _dstStart) & 3u);
                    p = (byte*)_streams[slot];
                    *dst = (byte)(*p++ + dst[lastOffset]);
                    _streams[slot] = (ulong)p;
                    dst++;
                }
            }
            return true;
        }

        public void CopyFinalLiterals(uint finalLen, ref byte* dst, nint lastOffset)
        {
            while (finalLen > 0)
            {
                int slot = (int)((nuint)(dst - _dstStart) & 3u);
                byte* p = (byte*)_streams[slot];
                *dst = (byte)(*p++ + dst[lastOffset]);
                _streams[slot] = (ulong)p;
                dst++;
                finalLen--;
            }
        }
    }

    private struct LeviathanModeSubAndF : ILeviathanMode
    {
        private readonly byte* _dstStart;
        private fixed ulong _streams[16];

        public LeviathanModeSubAndF(LeviathanLzTable* lzt, byte* dstStart)
        {
            _dstStart = dstStart;
            for (int i = 0; i < 16; i++)
            {
                _streams[i] = lzt->LitStreamPtrs[i];
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool CopyLiterals(uint cmd, ref byte* dst, ref int* lenStream, byte* matchZoneEnd, nint lastOffset)
        {
            uint litCmd = cmd & 0x18u;
            if (litCmd == 0x18)
            {
                uint litlen = (uint)(*lenStream++ & 0xffffff);
                if (matchZoneEnd < dst || litlen > (nuint)(matchZoneEnd - dst))
                {
                    return false;
                }
                while (litlen != 0)
                {
                    int slot = (int)((nuint)(dst - _dstStart) & 15u);
                    byte* p = (byte*)_streams[slot];
                    *dst = (byte)(*p++ + dst[lastOffset]);
                    _streams[slot] = (ulong)p;
                    dst++;
                    litlen--;
                }
            }
            else if (litCmd != 0)
            {
                int slot = (int)((nuint)(dst - _dstStart) & 15u);
                byte* p = (byte*)_streams[slot];
                *dst = (byte)(*p++ + dst[lastOffset]);
                _streams[slot] = (ulong)p;
                dst++;
                if (litCmd == 0x10)
                {
                    slot = (int)((nuint)(dst - _dstStart) & 15u);
                    p = (byte*)_streams[slot];
                    *dst = (byte)(*p++ + dst[lastOffset]);
                    _streams[slot] = (ulong)p;
                    dst++;
                }
            }
            return true;
        }

        public void CopyFinalLiterals(uint finalLen, ref byte* dst, nint lastOffset)
        {
            while (finalLen > 0)
            {
                int slot = (int)((nuint)(dst - _dstStart) & 15u);
                byte* p = (byte*)_streams[slot];
                *dst = (byte)(*p++ + dst[lastOffset]);
                _streams[slot] = (ulong)p;
                dst++;
                finalLen--;
            }
        }
    }

    private struct LeviathanModeO1 : ILeviathanMode
    {
        private fixed ulong _streams[16];
        private fixed byte _nextLit[16];

        public LeviathanModeO1(LeviathanLzTable* lzt)
        {
            for (int i = 0; i < 16; i++)
            {
                byte* p = (byte*)lzt->LitStreamPtrs[i];
                _nextLit[i] = *p;
                _streams[i] = (ulong)(p + 1);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool CopyLiterals(uint cmd, ref byte* dst, ref int* lenStream, byte* matchZoneEnd, nint lastOffset)
        {
            uint litCmd = cmd & 0x18u;
            if (litCmd == 0x18)
            {
                int litlen = *lenStream++;
                if (litlen <= 0)
                {
                    return false;
                }
                uint context = dst[-1];
                do
                {
                    int slot = (int)(context >> 4);
                    context = _nextLit[slot];
                    *dst++ = (byte)context;
                    byte* p = (byte*)_streams[slot];
                    _nextLit[slot] = *p++;
                    _streams[slot] = (ulong)p;
                }
                while (--litlen != 0);
            }
            else if (litCmd != 0)
            {
                uint context = dst[-1];
                int slot = (int)(context >> 4);
                context = _nextLit[slot];
                *dst++ = (byte)context;
                byte* p = (byte*)_streams[slot];
                _nextLit[slot] = *p++;
                _streams[slot] = (ulong)p;
                if (litCmd == 0x10)
                {
                    slot = (int)(context >> 4);
                    context = _nextLit[slot];
                    *dst++ = (byte)context;
                    p = (byte*)_streams[slot];
                    _nextLit[slot] = *p++;
                    _streams[slot] = (ulong)p;
                }
            }
            return true;
        }

        public void CopyFinalLiterals(uint finalLen, ref byte* dst, nint lastOffset)
        {
            uint context = dst[-1];
            while (finalLen != 0)
            {
                int slot = (int)(context >> 4);
                context = _nextLit[slot];
                *dst++ = (byte)context;
                byte* p = (byte*)_streams[slot];
                _nextLit[slot] = *p++;
                _streams[slot] = (ulong)p;
                finalLen--;
            }
        }
    }

    private static bool LeviathanProcessLz<TMode>(
        ref TMode mode,
        bool multiCmd,
        LeviathanLzTable* lzt,
        byte* dst,
        byte* dstStart,
        byte* dstEnd,
        byte* windowBase)
        where TMode : struct, ILeviathanMode
    {
        byte* cmdStream = lzt->CmdStream;
        byte* cmdStreamEnd = cmdStream + lzt->CmdStreamSize;
        int* lenStream = lzt->LenStream;
        int* lenStreamEnd = lenStream + lzt->LenStreamSize;
        int* offsStream = lzt->OffsStream;
        int* offsStreamEnd = offsStream + lzt->OffsStreamSize;
        byte* matchZoneEnd = dstEnd - dstStart >= 16 ? dstEnd - 16 : dstStart;

        int* recentOffs = stackalloc int[16];
        recentOffs[8] = recentOffs[9] = recentOffs[10] = recentOffs[11] = -8;
        recentOffs[12] = recentOffs[13] = recentOffs[14] = -8;

        nint offset = -8;

        uint cmdStreamLeft = 0;
        byte** multiCmdStream = stackalloc byte*[8];
        int currentCmdSlot = 0;
        if (multiCmd)
        {
            for (int i = 0; i < 8; i++)
            {
                multiCmdStream[i] = (byte*)lzt->MultiCmdPtrs[i];
            }
            cmdStreamLeft = (uint)lzt->CmdStreamSize;
            currentCmdSlot = (int)((nuint)(dst - dstStart) & 7u);
            cmdStream = multiCmdStream[currentCmdSlot];
        }

        for (;;)
        {
            uint cmd;
            if (!multiCmd)
            {
                if (cmdStream >= cmdStreamEnd)
                {
                    break;
                }
                cmd = *cmdStream++;
            }
            else
            {
                if (cmdStreamLeft == 0)
                {
                    break;
                }
                cmdStreamLeft--;
                cmd = *cmdStream;
                multiCmdStream[currentCmdSlot] = cmdStream + 1;
            }

            uint offsIndex = cmd >> 5;
            uint matchlen = (cmd & 7u) + 2u;

            recentOffs[15] = *offsStream;

            if (!mode.CopyLiterals(cmd, ref dst, ref lenStream, matchZoneEnd, offset))
            {
                return false;
            }

            offset = recentOffs[(int)offsIndex + 8];
            for (int k = (int)offsIndex + 8; k > 8; k--)
            {
                recentOffs[k] = recentOffs[k - 1];
            }
            recentOffs[8] = (int)offset;
            if (offsIndex == 7)
            {
                offsStream++;
            }

            if ((nuint)offset < (nuint)(windowBase - dst))
            {
                return false;
            }
            byte* copyfrom = dst + offset;

            if (matchlen == 9)
            {
                if (lenStream >= lenStreamEnd)
                {
                    return false;
                }
                matchlen = (uint)(*--lenStreamEnd + 6);
                OozBitOps.Copy64(dst, copyfrom);
                OozBitOps.Copy64(dst + 8, copyfrom + 8);
                byte* nextDst = dst + matchlen;
                if (multiCmd)
                {
                    currentCmdSlot = (int)((nuint)(nextDst - dstStart) & 7u);
                    cmdStream = multiCmdStream[currentCmdSlot];
                }
                if (matchlen > 16)
                {
                    if (dstEnd - 8 < dst || matchlen > (nuint)(dstEnd - 8 - dst))
                    {
                        return false;
                    }
                    OozBitOps.Copy64(dst + 16, copyfrom + 16);
                    do
                    {
                        OozBitOps.Copy64(dst + 24, copyfrom + 24);
                        matchlen -= 8;
                        dst += 8;
                        copyfrom += 8;
                    }
                    while (matchlen > 24);
                }
                dst = nextDst;
            }
            else
            {
                OozBitOps.Copy64(dst, copyfrom);
                dst += matchlen;
                if (multiCmd)
                {
                    currentCmdSlot = (int)((nuint)(dst - dstStart) & 7u);
                    cmdStream = multiCmdStream[currentCmdSlot];
                }
            }
        }

        if (offsStream != offsStreamEnd || lenStream != lenStreamEnd)
        {
            return false;
        }

        if (dst < dstEnd)
        {
            mode.CopyFinalLiterals((uint)(dstEnd - dst), ref dst, offset);
        }
        else if (dst != dstEnd)
        {
            return false;
        }

        return true;
    }

    private static bool LeviathanProcessLzRuns(int chunkType, byte* dst, int dstSize, long offset, LeviathanLzTable* lzt)
    {
        byte* dstCur = dst + (offset == 0 ? 8 : 0);
        byte* dstEnd = dst + dstSize;
        byte* windowBase = dst - offset;
        bool multiCmd = lzt->CmdStream == null;

        switch (chunkType)
        {
            case 0:
            {
                LeviathanModeSub m = new(lzt);
                return LeviathanProcessLz(ref m, multiCmd, lzt, dstCur, dst, dstEnd, windowBase);
            }
            case 1:
            {
                LeviathanModeRaw m = new(lzt);
                return LeviathanProcessLz(ref m, multiCmd, lzt, dstCur, dst, dstEnd, windowBase);
            }
            case 2:
            {
                LeviathanModeLamSub m = new(lzt);
                return LeviathanProcessLz(ref m, multiCmd, lzt, dstCur, dst, dstEnd, windowBase);
            }
            case 3:
            {
                LeviathanModeSubAnd3 m = new(lzt, dst);
                return LeviathanProcessLz(ref m, multiCmd, lzt, dstCur, dst, dstEnd, windowBase);
            }
            case 4:
            {
                LeviathanModeO1 m = new(lzt);
                return LeviathanProcessLz(ref m, multiCmd, lzt, dstCur, dst, dstEnd, windowBase);
            }
            case 5:
            {
                LeviathanModeSubAndF m = new(lzt, dst);
                return LeviathanProcessLz(ref m, multiCmd, lzt, dstCur, dst, dstEnd, windowBase);
            }
            default:
                return false;
        }
    }

    private static int LeviathanDecodeQuantum(
        byte* dst,
        byte* dstEnd,
        byte* dstStart,
        byte* src,
        byte* srcEnd,
        byte* scratch,
        byte* scratchEnd)
    {
        byte* srcIn = src;

        while (dstEnd - dst != 0)
        {
            int dstCount = (int)Math.Min(dstEnd - dst, 0x20000);
            if (srcEnd - src < 4)
            {
                return -1;
            }
            int chunkHdr = src[2] | (src[1] << 8) | (src[0] << 16);
            int srcUsed;

            if ((chunkHdr & 0x800000) == 0)
            {
                byte* outPtr = dst;
                srcUsed = OozEntropy.DecodeBytes(ref outPtr, src, srcEnd, out int writtenBytes, dstCount, forceMemmove: true, scratch, scratchEnd);
                if (srcUsed < 0 || writtenBytes != dstCount)
                {
                    return -1;
                }
            }
            else
            {
                src += 3;
                srcUsed = chunkHdr & 0x7FFFF;
                int mode = (chunkHdr >> 19) & 0xF;
                if (srcEnd - src < srcUsed)
                {
                    return -1;
                }
                if (srcUsed < dstCount)
                {
                    long scratchUsage = Math.Min(Math.Min(3L * dstCount + 32 + 0xd000, 0x6C000L), scratchEnd - scratch);
                    if (scratchUsage < sizeof(LeviathanLzTable))
                    {
                        return -1;
                    }
                    LeviathanLzTable* lzt = (LeviathanLzTable*)scratch;
                    if (!LeviathanReadLzTable(mode, src, src + srcUsed, dst, dstCount, dst - dstStart, scratch + sizeof(LeviathanLzTable), scratch + scratchUsage, lzt))
                    {
                        return -1;
                    }
                    if (!LeviathanProcessLzRuns(mode, dst, dstCount, dst - dstStart, lzt))
                    {
                        return -1;
                    }
                }
                else if (srcUsed > dstCount || mode != 0)
                {
                    return -1;
                }
                else
                {
                    Buffer.MemoryCopy(src, dst, dstCount, dstCount);
                }
            }

            src += srcUsed;
            dst += dstCount;
        }

        return (int)(src - srcIn);
    }

    #endregion

    #region Mermaid / Selkie

    private static int MermaidDecodeFarOffsets(byte* src, byte* srcEnd, uint* output, uint outputSize, long offset)
    {
        byte* srcCur = src;
        if (offset < 0xC00000 - 1)
        {
            for (uint i = 0; i < outputSize; i++)
            {
                if (srcEnd - srcCur < 3)
                {
                    return -1;
                }
                uint off = (uint)(srcCur[0] | (srcCur[1] << 8) | (srcCur[2] << 16));
                srcCur += 3;
                output[i] = off;
                if (off > offset)
                {
                    return -1;
                }
            }
            return (int)(srcCur - src);
        }

        for (uint i = 0; i < outputSize; i++)
        {
            if (srcEnd - srcCur < 3)
            {
                return -1;
            }
            uint off = (uint)(srcCur[0] | (srcCur[1] << 8) | (srcCur[2] << 16));
            srcCur += 3;
            if (off >= 0xC00000u)
            {
                if (srcCur == srcEnd)
                {
                    return -1;
                }
                off += (uint)(*srcCur++) << 22;
            }
            output[i] = off;
            if (off > offset)
            {
                return -1;
            }
        }
        return (int)(srcCur - src);
    }

    private static void MermaidCombineOffs16(ushort* dst, int size, byte* lo, byte* hi)
    {
        for (int i = 0; i < size; i++)
        {
            dst[i] = (ushort)(lo[i] + hi[i] * 256);
        }
    }

    private static bool MermaidReadLzTable(
        int mode,
        byte* src,
        byte* srcEnd,
        byte* dst,
        int dstSize,
        long offset,
        byte* scratch,
        byte* scratchEnd,
        MermaidLzTable* lz)
    {
        if (mode > 1 || srcEnd - src < 10)
        {
            return false;
        }

        if (offset == 0)
        {
            OozBitOps.Copy64(dst, src);
            dst += 8;
            src += 8;
        }

        byte* outPtr = scratch;
        int n = OozEntropy.DecodeBytes(ref outPtr, src, srcEnd, out int decodeCount, Math.Min(scratchEnd - scratch, dstSize), false, scratch, scratchEnd);
        if (n < 0) return false;
        src += n;
        lz->LitStream = outPtr;
        lz->LitStreamEnd = outPtr + decodeCount;
        scratch += decodeCount;

        outPtr = scratch;
        n = OozEntropy.DecodeBytes(ref outPtr, src, srcEnd, out decodeCount, Math.Min(scratchEnd - scratch, dstSize), false, scratch, scratchEnd);
        if (n < 0) return false;
        src += n;
        lz->CmdStream = outPtr;
        lz->CmdStreamEnd = outPtr + decodeCount;
        scratch += decodeCount;

        lz->CmdStream2OffsEnd = (uint)decodeCount;
        if (dstSize <= 0x10000)
        {
            lz->CmdStream2Offs = (uint)decodeCount;
        }
        else
        {
            if (srcEnd - src < 2) return false;
            lz->CmdStream2Offs = *(ushort*)src;
            src += 2;
            if (lz->CmdStream2Offs > lz->CmdStream2OffsEnd) return false;
        }

        if (srcEnd - src < 2) return false;

        int off16Count = *(ushort*)src;
        if (off16Count == 0xffff)
        {
            src += 2;
            byte* off16Hi = scratch;
            n = OozEntropy.DecodeBytes(ref off16Hi, src, srcEnd, out int off16HiCount, Math.Min(scratchEnd - scratch, dstSize >> 1), false, scratch, scratchEnd);
            if (n < 0) return false;
            src += n;
            scratch += off16HiCount;

            byte* off16Lo = scratch;
            n = OozEntropy.DecodeBytes(ref off16Lo, src, srcEnd, out int off16LoCount, Math.Min(scratchEnd - scratch, dstSize >> 1), false, scratch, scratchEnd);
            if (n < 0 || off16LoCount != off16HiCount) return false;
            src += n;
            scratch += off16LoCount;

            scratch = OozBitOps.AlignPointer(scratch, 2);
            lz->Off16Stream = (ushort*)scratch;
            if (scratch + (nint)off16LoCount * 2 > scratchEnd) return false;
            scratch += (nint)off16LoCount * 2;
            lz->Off16StreamEnd = (ushort*)scratch;
            MermaidCombineOffs16(lz->Off16Stream, off16LoCount, off16Lo, off16Hi);
        }
        else
        {
            if (srcEnd - src < 2 + off16Count * 2) return false;
            lz->Off16Stream = (ushort*)(src + 2);
            src += 2 + off16Count * 2;
            lz->Off16StreamEnd = (ushort*)src;
        }

        if (srcEnd - src < 3) return false;
        uint tmp = (uint)(src[0] | (src[1] << 8) | (src[2] << 16));
        src += 3;

        if (tmp != 0)
        {
            uint off32Size1 = tmp >> 12;
            uint off32Size2 = tmp & 0xFFFu;
            if (off32Size1 == 4095)
            {
                if (srcEnd - src < 2) return false;
                off32Size1 = *(ushort*)src;
                src += 2;
            }
            if (off32Size2 == 4095)
            {
                if (srcEnd - src < 2) return false;
                off32Size2 = *(ushort*)src;
                src += 2;
            }
            lz->Off32Size1 = off32Size1;
            lz->Off32Size2 = off32Size2;

            if (scratch + 4L * (off32Size2 + off32Size1) + 64 > scratchEnd)
            {
                return false;
            }

            scratch = OozBitOps.AlignPointer(scratch, 4);
            lz->Off32Stream1 = (uint*)scratch;
            scratch += (nint)off32Size1 * 4;
            new Span<byte>(scratch, 32).Clear();
            scratch += 32;

            lz->Off32Stream2 = (uint*)scratch;
            scratch += (nint)off32Size2 * 4;
            new Span<byte>(scratch, 32).Clear();
            scratch += 32;

            n = MermaidDecodeFarOffsets(src, srcEnd, lz->Off32Stream1, off32Size1, offset);
            if (n < 0) return false;
            src += n;

            n = MermaidDecodeFarOffsets(src, srcEnd, lz->Off32Stream2, off32Size2, offset + 0x10000);
            if (n < 0) return false;
            src += n;
        }
        else
        {
            if (scratchEnd - scratch < 32) return false;
            lz->Off32Size1 = 0;
            lz->Off32Size2 = 0;
            lz->Off32Stream1 = (uint*)scratch;
            lz->Off32Stream2 = (uint*)scratch;
            new Span<byte>(scratch, 32).Clear();
        }

        lz->LengthStream = src;
        return true;
    }

    private static byte* MermaidMode0(
        byte* dst,
        int dstSize,
        byte* srcEnd,
        MermaidLzTable* lz,
        ref int savedDist,
        int startOff)
    {
        byte* dstEnd = dst + dstSize;
        byte* cmdStream = lz->CmdStream;
        byte* cmdStreamEnd = lz->CmdStreamEnd;
        byte* lengthStream = lz->LengthStream;
        byte* litStream = lz->LitStream;
        byte* litStreamEnd = lz->LitStreamEnd;
        ushort* off16Stream = lz->Off16Stream;
        ushort* off16StreamEnd = lz->Off16StreamEnd;
        uint* off32Stream = lz->Off32Stream;
        uint* off32StreamEnd = lz->Off32StreamEnd;
        long recentOffs = savedDist;
        byte* dstBegin = dst;

        dst += startOff;

        while (cmdStream < cmdStreamEnd)
        {
            uint cmd = *cmdStream++;
            if (cmd >= 24)
            {
                uint litlen = cmd & 7u;
                OozBitOps.Copy64Add(dst, litStream, dst + recentOffs);
                dst += litlen;
                litStream += litlen;
                if ((cmd & 0x80u) == 0)
                {
                    recentOffs = -(*off16Stream++);
                }
                byte* match = dst + recentOffs;
                OozBitOps.Copy64(dst, match);
                OozBitOps.Copy64(dst + 8, match + 8);
                dst += (cmd >> 3) & 0xFu;
            }
            else if (cmd > 2)
            {
                nint length = (nint)cmd + 5;
                if (off32Stream == off32StreamEnd) return null;
                byte* match = dstBegin - *off32Stream++;
                recentOffs = match - dst;
                if (dstEnd - dst < length) return null;
                OozBitOps.Copy64(dst, match);
                OozBitOps.Copy64(dst + 8, match + 8);
                OozBitOps.Copy64(dst + 16, match + 16);
                OozBitOps.Copy64(dst + 24, match + 24);
                dst += length;
            }
            else if (cmd == 0)
            {
                if (srcEnd - lengthStream == 0) return null;
                nint length = *lengthStream;
                if (length > 251)
                {
                    if (srcEnd - lengthStream < 3) return null;
                    length += (nint)(*(ushort*)(lengthStream + 1)) * 4;
                    lengthStream += 2;
                }
                lengthStream += 1;
                length += 64;
                if (dstEnd - dst < length || litStreamEnd - litStream < length) return null;
                do
                {
                    OozBitOps.Copy64Add(dst, litStream, dst + recentOffs);
                    OozBitOps.Copy64Add(dst + 8, litStream + 8, dst + recentOffs + 8);
                    dst += 16;
                    litStream += 16;
                    length -= 16;
                }
                while (length > 0);
                dst += length;
                litStream += length;
            }
            else if (cmd == 1)
            {
                if (srcEnd - lengthStream == 0) return null;
                nint length = *lengthStream;
                if (length > 251)
                {
                    if (srcEnd - lengthStream < 3) return null;
                    length += (nint)(*(ushort*)(lengthStream + 1)) * 4;
                    lengthStream += 2;
                }
                lengthStream += 1;
                length += 91;
                if (off16Stream == off16StreamEnd) return null;
                byte* match = dst - *off16Stream++;
                recentOffs = match - dst;
                do
                {
                    OozBitOps.Copy64(dst, match);
                    OozBitOps.Copy64(dst + 8, match + 8);
                    dst += 16;
                    match += 16;
                    length -= 16;
                }
                while (length > 0);
                dst += length;
            }
            else
            {
                if (srcEnd - lengthStream == 0) return null;
                nint length = *lengthStream;
                if (length > 251)
                {
                    if (srcEnd - lengthStream < 3) return null;
                    length += (nint)(*(ushort*)(lengthStream + 1)) * 4;
                    lengthStream += 2;
                }
                lengthStream += 1;
                length += 29;
                if (off32Stream == off32StreamEnd) return null;
                byte* match = dstBegin - *off32Stream++;
                recentOffs = match - dst;
                do
                {
                    OozBitOps.Copy64(dst, match);
                    OozBitOps.Copy64(dst + 8, match + 8);
                    dst += 16;
                    match += 16;
                    length -= 16;
                }
                while (length > 0);
                dst += length;
            }
        }

        long tail = dstEnd - dst;
        while (tail >= 8)
        {
            OozBitOps.Copy64Add(dst, litStream, dst + recentOffs);
            dst += 8;
            litStream += 8;
            tail -= 8;
        }
        while (tail > 0)
        {
            *dst = (byte)(*litStream++ + dst[recentOffs]);
            dst++;
            tail--;
        }

        savedDist = (int)recentOffs;
        lz->LengthStream = lengthStream;
        lz->Off16Stream = off16Stream;
        lz->LitStream = litStream;
        return lengthStream;
    }

    private static byte* MermaidMode1(
        byte* dst,
        int dstSize,
        byte* srcEnd,
        MermaidLzTable* lz,
        ref int savedDist,
        int startOff)
    {
        byte* dstEnd = dst + dstSize;
        byte* cmdStream = lz->CmdStream;
        byte* cmdStreamEnd = lz->CmdStreamEnd;
        byte* lengthStream = lz->LengthStream;
        byte* litStream = lz->LitStream;
        byte* litStreamEnd = lz->LitStreamEnd;
        ushort* off16Stream = lz->Off16Stream;
        ushort* off16StreamEnd = lz->Off16StreamEnd;
        uint* off32Stream = lz->Off32Stream;
        uint* off32StreamEnd = lz->Off32StreamEnd;
        long recentOffs = savedDist;
        byte* dstBegin = dst;

        dst += startOff;

        while (cmdStream < cmdStreamEnd)
        {
            uint flag = *cmdStream++;
            if (flag >= 24)
            {
                uint litlen = flag & 7u;
                OozBitOps.Copy64(dst, litStream);
                dst += litlen;
                litStream += litlen;
                if ((flag & 0x80u) == 0)
                {
                    recentOffs = -(*off16Stream++);
                }
                byte* match = dst + recentOffs;
                OozBitOps.Copy64(dst, match);
                OozBitOps.Copy64(dst + 8, match + 8);
                dst += (flag >> 3) & 0xFu;
            }
            else if (flag > 2)
            {
                nint length = (nint)flag + 5;
                if (off32Stream == off32StreamEnd) return null;
                byte* match = dstBegin - *off32Stream++;
                recentOffs = match - dst;
                if (dstEnd - dst < length) return null;
                OozBitOps.Copy64(dst, match);
                OozBitOps.Copy64(dst + 8, match + 8);
                OozBitOps.Copy64(dst + 16, match + 16);
                OozBitOps.Copy64(dst + 24, match + 24);
                dst += length;
            }
            else if (flag == 0)
            {
                if (srcEnd - lengthStream == 0) return null;
                nint length = *lengthStream;
                if (length > 251)
                {
                    if (srcEnd - lengthStream < 3) return null;
                    length += (nint)(*(ushort*)(lengthStream + 1)) * 4;
                    lengthStream += 2;
                }
                lengthStream += 1;
                length += 64;
                if (dstEnd - dst < length || litStreamEnd - litStream < length) return null;
                do
                {
                    OozBitOps.Copy64(dst, litStream);
                    OozBitOps.Copy64(dst + 8, litStream + 8);
                    dst += 16;
                    litStream += 16;
                    length -= 16;
                }
                while (length > 0);
                dst += length;
                litStream += length;
            }
            else if (flag == 1)
            {
                if (srcEnd - lengthStream == 0) return null;
                nint length = *lengthStream;
                if (length > 251)
                {
                    if (srcEnd - lengthStream < 3) return null;
                    length += (nint)(*(ushort*)(lengthStream + 1)) * 4;
                    lengthStream += 2;
                }
                lengthStream += 1;
                length += 91;
                if (off16Stream == off16StreamEnd) return null;
                byte* match = dst - *off16Stream++;
                recentOffs = match - dst;
                do
                {
                    OozBitOps.Copy64(dst, match);
                    OozBitOps.Copy64(dst + 8, match + 8);
                    dst += 16;
                    match += 16;
                    length -= 16;
                }
                while (length > 0);
                dst += length;
            }
            else
            {
                if (srcEnd - lengthStream == 0) return null;
                nint length = *lengthStream;
                if (length > 251)
                {
                    if (srcEnd - lengthStream < 3) return null;
                    length += (nint)(*(ushort*)(lengthStream + 1)) * 4;
                    lengthStream += 2;
                }
                lengthStream += 1;
                length += 29;
                if (off32Stream == off32StreamEnd) return null;
                byte* match = dstBegin - *off32Stream++;
                recentOffs = match - dst;
                do
                {
                    OozBitOps.Copy64(dst, match);
                    OozBitOps.Copy64(dst + 8, match + 8);
                    dst += 16;
                    match += 16;
                    length -= 16;
                }
                while (length > 0);
                dst += length;
            }
        }

        long tail = dstEnd - dst;
        while (tail >= 8)
        {
            OozBitOps.Copy64(dst, litStream);
            dst += 8;
            litStream += 8;
            tail -= 8;
        }
        while (tail > 0)
        {
            *dst++ = *litStream++;
            tail--;
        }

        savedDist = (int)recentOffs;
        lz->LengthStream = lengthStream;
        lz->Off16Stream = off16Stream;
        lz->LitStream = litStream;
        return lengthStream;
    }

    private static bool MermaidProcessLzRuns(
        int mode,
        byte* srcEnd,
        byte* dst,
        int dstSize,
        long offset,
        MermaidLzTable* lz)
    {
        int savedDist = -8;
        byte* srcCur = null;

        for (int iteration = 0; iteration < 2; iteration++)
        {
            int dstSizeCur = Math.Min(dstSize, 0x10000);
            if (iteration == 0)
            {
                lz->Off32Stream = lz->Off32Stream1;
                lz->Off32StreamEnd = lz->Off32Stream1 + lz->Off32Size1;
                lz->CmdStreamEnd = lz->CmdStream + lz->CmdStream2Offs;
            }
            else
            {
                lz->Off32Stream = lz->Off32Stream2;
                lz->Off32StreamEnd = lz->Off32Stream2 + lz->Off32Size2;
                lz->CmdStreamEnd = lz->CmdStream + lz->CmdStream2OffsEnd;
                lz->CmdStream += lz->CmdStream2Offs;
            }

            int startOff = offset == 0 && iteration == 0 ? 8 : 0;
            srcCur = mode == 0
                ? MermaidMode0(dst, dstSizeCur, srcEnd, lz, ref savedDist, startOff)
                : MermaidMode1(dst, dstSizeCur, srcEnd, lz, ref savedDist, startOff);

            if (srcCur == null)
            {
                return false;
            }

            dst += dstSizeCur;
            dstSize -= dstSizeCur;
            if (dstSize == 0)
            {
                break;
            }
        }

        return srcCur == srcEnd;
    }

    private static int MermaidDecodeQuantum(
        byte* dst,
        byte* dstEnd,
        byte* dstStart,
        byte* src,
        byte* srcEnd,
        byte* temp,
        byte* tempEnd)
    {
        byte* srcIn = src;

        while (dstEnd - dst != 0)
        {
            int dstCount = (int)Math.Min(dstEnd - dst, 0x20000);
            if (srcEnd - src < 4)
            {
                return -1;
            }
            int chunkHdr = src[2] | (src[1] << 8) | (src[0] << 16);
            int srcUsed;

            if ((chunkHdr & 0x800000) == 0)
            {
                byte* outPtr = dst;
                srcUsed = OozEntropy.DecodeBytes(ref outPtr, src, srcEnd, out int writtenBytes, dstCount, forceMemmove: true, temp, tempEnd);
                if (srcUsed < 0 || writtenBytes != dstCount)
                {
                    return -1;
                }
            }
            else
            {
                src += 3;
                srcUsed = chunkHdr & 0x7FFFF;
                int mode = (chunkHdr >> 19) & 0xF;
                if (srcEnd - src < srcUsed)
                {
                    return -1;
                }
                if (srcUsed < dstCount)
                {
                    int tempUsage = Math.Min(2 * dstCount + 32, 0x40000);
                    MermaidLzTable* lz = (MermaidLzTable*)temp;
                    if (!MermaidReadLzTable(mode, src, src + srcUsed, dst, dstCount, dst - dstStart, temp + sizeof(MermaidLzTable), temp + tempUsage, lz))
                    {
                        return -1;
                    }
                    if (!MermaidProcessLzRuns(mode, src + srcUsed, dst, dstCount, dst - dstStart, lz))
                    {
                        return -1;
                    }
                }
                else if (srcUsed > dstCount || mode != 0)
                {
                    return -1;
                }
                else
                {
                    Buffer.MemoryCopy(src, dst, dstCount, dstCount);
                }
            }

            src += srcUsed;
            dst += dstCount;
        }

        return (int)(src - srcIn);
    }

    #endregion
}
