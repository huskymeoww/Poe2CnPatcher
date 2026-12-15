using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Poe2CnPatcher.Core.Bundles;

[StructLayout(LayoutKind.Sequential)]
internal struct HuffRange
{
    public ushort Symbol;
    public ushort Num;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct HuffReader
{
    public byte* Output;
    public byte* OutputEnd;
    public byte* Src;
    public byte* SrcMid;
    public byte* SrcEnd;
    public byte* SrcMidOrg;
    public int SrcBitPos;
    public int SrcMidBitPos;
    public int SrcEndBitPos;
    public uint SrcBits;
    public uint SrcMidBits;
    public uint SrcEndBits;
}

[StructLayout(LayoutKind.Sequential)]
internal struct TansLutEnt
{
    public uint X;
    public byte BitsX;
    public byte Symbol;
    public ushort W;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct TansDecoderParams
{
    public TansLutEnt* Lut;
    public byte* Dst;
    public byte* DstEnd;
    public byte* PtrF;
    public byte* PtrB;
    public uint BitsF;
    public uint BitsB;
    public int BitPosF;
    public int BitPosB;
    public uint State0;
    public uint State1;
    public uint State2;
    public uint State3;
    public uint State4;
}

internal static unsafe class OozEntropy
{
    private static ReadOnlySpan<uint> CodePrefixOrigin =>
        [0x0, 0x0, 0x2, 0x6, 0xE, 0x1E, 0x3E, 0x7E, 0xFE, 0x1FE, 0x2FE, 0x3FE];

    public static int GetBlockSize(byte* src, byte* srcEnd, out int destSize, int destCapacity)
    {
        byte* srcOrg = src;
        destSize = 0;

        if (srcEnd - src < 2)
        {
            return -1;
        }

        int chunkType = (src[0] >> 4) & 0x7;
        if (chunkType == 0)
        {
            int rawSize;
            if (src[0] >= 0x80)
            {
                rawSize = ((src[0] << 8) | src[1]) & 0xFFF;
                src += 2;
            }
            else
            {
                if (srcEnd - src < 3)
                {
                    return -1;
                }
                rawSize = (src[0] << 16) | (src[1] << 8) | src[2];
                if ((rawSize & ~0x3ffff) != 0)
                {
                    return -1;
                }
                src += 3;
            }

            if (rawSize > destCapacity || srcEnd - src < rawSize)
            {
                return -1;
            }
            destSize = rawSize;
            return (int)(src + rawSize - srcOrg);
        }

        if (chunkType >= 6)
        {
            return -1;
        }

        int srcSize;
        int dstSize;
        if (src[0] >= 0x80)
        {
            if (srcEnd - src < 3)
            {
                return -1;
            }
            uint bits = (uint)((src[0] << 16) | (src[1] << 8) | src[2]);
            srcSize = (int)(bits & 0x3ffu);
            dstSize = srcSize + (int)((bits >> 10) & 0x3ffu) + 1;
            src += 3;
        }
        else
        {
            if (srcEnd - src < 5)
            {
                return -1;
            }
            uint bits = (uint)((src[1] << 24) | (src[2] << 16) | (src[3] << 8) | src[4]);
            srcSize = (int)(bits & 0x3ffffu);
            dstSize = (int)((((bits >> 18) | ((uint)src[0] << 14)) & 0x3FFFFu) + 1u);
            if (srcSize >= dstSize)
            {
                return -1;
            }
            src += 5;
        }

        if (srcEnd - src < srcSize || dstSize > destCapacity)
        {
            return -1;
        }
        destSize = dstSize;
        return srcSize;
    }

    public static int DecodeBytes(
        ref byte* output,
        byte* src,
        byte* srcEnd,
        out int decodedSize,
        long outputSize,
        bool forceMemmove,
        byte* scratch,
        byte* scratchEnd)
    {
        byte* srcOrg = src;
        decodedSize = 0;

        if (srcEnd - src < 2)
        {
            return -1;
        }

        int chunkType = (src[0] >> 4) & 0x7;
        if (chunkType == 0)
        {
            int rawSize;
            if (src[0] >= 0x80)
            {
                rawSize = ((src[0] << 8) | src[1]) & 0xFFF;
                src += 2;
            }
            else
            {
                if (srcEnd - src < 3)
                {
                    return -1;
                }
                rawSize = (src[0] << 16) | (src[1] << 8) | src[2];
                if ((rawSize & ~0x3ffff) != 0)
                {
                    return -1;
                }
                src += 3;
            }

            if (rawSize > outputSize || srcEnd - src < rawSize)
            {
                return -1;
            }

            decodedSize = rawSize;
            if (forceMemmove)
            {
                Buffer.MemoryCopy(src, output, outputSize, rawSize);
            }
            else
            {
                output = src;
            }
            return (int)(src + rawSize - srcOrg);
        }

        int srcSize;
        int dstSize;
        if (src[0] >= 0x80)
        {
            if (srcEnd - src < 3)
            {
                return -1;
            }
            uint bits = (uint)((src[0] << 16) | (src[1] << 8) | src[2]);
            srcSize = (int)(bits & 0x3ffu);
            dstSize = srcSize + (int)((bits >> 10) & 0x3ffu) + 1;
            src += 3;
        }
        else
        {
            if (srcEnd - src < 5)
            {
                return -1;
            }
            uint bits = (uint)((src[1] << 24) | (src[2] << 16) | (src[3] << 8) | src[4]);
            srcSize = (int)(bits & 0x3ffffu);
            dstSize = (int)((((bits >> 18) | ((uint)src[0] << 14)) & 0x3FFFFu) + 1u);
            if (srcSize >= dstSize)
            {
                return -1;
            }
            src += 5;
        }

        if (srcEnd - src < srcSize || dstSize > outputSize)
        {
            return -1;
        }

        byte* dst = output;
        if (dst == scratch)
        {
            if (scratchEnd - scratch < dstSize)
            {
                return -1;
            }
            scratch += dstSize;
        }

        int srcUsed = chunkType switch
        {
            1 => DecodeTans(src, srcSize, dst, dstSize, scratch, scratchEnd),
            2 or 4 => DecodeBytesType12(src, srcSize, dst, dstSize, chunkType >> 1),
            3 => DecodeRle(src, srcSize, dst, dstSize, scratch, scratchEnd),
            5 => DecodeRecursive(src, srcSize, dst, dstSize, scratch, scratchEnd),
            _ => -1
        };

        if (srcUsed != srcSize)
        {
            return -1;
        }

        decodedSize = dstSize;
        return (int)(src + srcSize - srcOrg);
    }

    public static int DecodeMultiArray(
        byte* src,
        byte* srcEnd,
        byte* dst,
        byte* dstEnd,
        byte** arrayData,
        int* arrayLens,
        int arrayCount,
        out int totalSizeOut,
        bool forceMemmove,
        byte* scratch,
        byte* scratchEnd)
    {
        byte* srcOrg = src;
        totalSizeOut = 0;

        if (srcEnd - src < 4)
        {
            return -1;
        }

        int numArraysInFile = *src++;
        if ((numArraysInFile & 0x80) == 0)
        {
            return -1;
        }
        numArraysInFile &= 0x3f;

        if (dst == scratch)
        {
            long avail = scratchEnd - scratch - 0xc000;
            if (avail < 0)
            {
                return -1;
            }
            scratch += avail >> 1;
            dstEnd = scratch;
        }

        int totalSize = 0;
        if (numArraysInFile == 0)
        {
            for (int idx = 0; idx < arrayCount; idx++)
            {
                byte* chunkDst = dst;
                int dec = DecodeBytes(ref chunkDst, src, srcEnd, out int decodedSize, dstEnd - dst, forceMemmove, scratch, scratchEnd);
                if (dec < 0)
                {
                    return -1;
                }
                dst += decodedSize;
                arrayLens[idx] = decodedSize;
                arrayData[idx] = chunkDst;
                src += dec;
                totalSize += decodedSize;
            }
            totalSizeOut = totalSize;
            return (int)(src - srcOrg);
        }

        if (numArraysInFile > 32)
        {
            return -1;
        }

        byte** entropyArrayData = stackalloc byte*[32];
        int* entropyArraySize = stackalloc int[32];
        byte* scratchCur = scratch;

        for (int idx = 0; idx < numArraysInFile; idx++)
        {
            byte* chunkDst = scratchCur;
            int dec = DecodeBytes(ref chunkDst, src, srcEnd, out int decodedSize, scratchEnd - scratchCur, forceMemmove, scratchCur, scratchEnd);
            if (dec < 0)
            {
                return -1;
            }
            entropyArrayData[idx] = chunkDst;
            entropyArraySize[idx] = decodedSize;
            scratchCur += decodedSize;
            totalSize += decodedSize;
            src += dec;
        }
        totalSizeOut = totalSize;

        if (srcEnd - src < 3)
        {
            return -1;
        }

        int q = *(ushort*)src;
        src += 2;

        if (GetBlockSize(src, srcEnd, out int numIndexes, totalSize) < 0)
        {
            return -1;
        }

        int numLens = numIndexes - arrayCount;
        if (numLens < 1)
        {
            return -1;
        }

        if (scratchEnd - scratchCur < numIndexes)
        {
            return -1;
        }
        byte* intervalLenLog2 = scratchCur;
        scratchCur += numIndexes;

        if (scratchEnd - scratchCur < numIndexes)
        {
            return -1;
        }
        byte* intervalIndexes = scratchCur;
        scratchCur += numIndexes;

        if ((q & 0x8000) != 0)
        {
            int n = DecodeBytes(ref intervalIndexes, src, srcEnd, out int sizeOut, numIndexes, false, scratchCur, scratchEnd);
            if (n < 0 || sizeOut != numIndexes)
            {
                return -1;
            }
            src += n;

            for (int k = 0; k < numIndexes; k++)
            {
                int t = intervalIndexes[k];
                intervalLenLog2[k] = (byte)(t >> 4);
                intervalIndexes[k] = (byte)(t & 0xF);
            }
            numLens = numIndexes;
        }
        else
        {
            int lenLog2ChunkSize = numIndexes - arrayCount;
            int n = DecodeBytes(ref intervalIndexes, src, srcEnd, out int sizeOut, numIndexes, false, scratchCur, scratchEnd);
            if (n < 0 || sizeOut != numIndexes)
            {
                return -1;
            }
            src += n;

            n = DecodeBytes(ref intervalLenLog2, src, srcEnd, out sizeOut, lenLog2ChunkSize, false, scratchCur, scratchEnd);
            if (n < 0 || sizeOut != lenLog2ChunkSize)
            {
                return -1;
            }
            src += n;

            for (int k = 0; k < lenLog2ChunkSize; k++)
            {
                if (intervalLenLog2[k] > 16)
                {
                    return -1;
                }
            }
        }

        if (scratchEnd - scratchCur < 4)
        {
            return -1;
        }
        scratchCur = OozBitOps.AlignPointer(scratchCur, 4);
        if (scratchEnd - scratchCur < (nint)numLens * 4)
        {
            return -1;
        }
        uint* decodedIntervals = (uint*)scratchCur;

        int varbitsCompLen = q & 0x3FFF;
        if (srcEnd - src < varbitsCompLen)
        {
            return -1;
        }

        byte* f = src;
        uint bitsF = 0;
        int bitPosF = 24;

        byte* srcEndActual = src + varbitsCompLen;
        byte* b = srcEndActual;
        uint bitsB = 0;
        int bitPosB = 24;

        uint[] masks = OozBitOps.BitMasks;
        int i;
        for (i = 0; i + 2 <= numLens; i += 2)
        {
            bitsF |= BinaryPrimitives.ReverseEndianness(*(uint*)f) >> (24 - bitPosF);
            f += (bitPosF + 7) >> 3;

            bitsB |= ((uint*)b)[-1] >> (24 - bitPosB);
            b -= (bitPosB + 7) >> 3;

            int numBitsF = intervalLenLog2[i];
            int numBitsB = intervalLenLog2[i + 1];

            bitsF = System.Numerics.BitOperations.RotateLeft(bitsF | 1u, numBitsF);
            bitPosF += numBitsF - 8 * ((bitPosF + 7) >> 3);

            bitsB = System.Numerics.BitOperations.RotateLeft(bitsB | 1u, numBitsB);
            bitPosB += numBitsB - 8 * ((bitPosB + 7) >> 3);

            uint valueF = bitsF & masks[numBitsF];
            bitsF &= ~masks[numBitsF];

            uint valueB = bitsB & masks[numBitsB];
            bitsB &= ~masks[numBitsB];

            decodedIntervals[i] = valueF;
            decodedIntervals[i + 1] = valueB;
        }

        if (i < numLens)
        {
            bitsF |= BinaryPrimitives.ReverseEndianness(*(uint*)f) >> (24 - bitPosF);
            int numBitsF = intervalLenLog2[i];
            bitsF = System.Numerics.BitOperations.RotateLeft(bitsF | 1u, numBitsF);
            decodedIntervals[i] = bitsF & masks[numBitsF];
        }

        if (intervalIndexes[numIndexes - 1] != 0)
        {
            return -1;
        }

        int indi = 0;
        int leni = 0;
        int incrementLeni = (q & 0x8000) != 0 ? 1 : 0;

        for (int arri = 0; arri < arrayCount; arri++)
        {
            arrayData[arri] = dst;
            if (indi >= numIndexes)
            {
                return -1;
            }

            int source;
            while ((source = intervalIndexes[indi++]) != 0)
            {
                if (source > numArraysInFile || leni >= numLens)
                {
                    return -1;
                }
                int curLen = (int)decodedIntervals[leni++];
                int bytesLeft = entropyArraySize[source - 1];
                if (curLen > bytesLeft || curLen > dstEnd - dst)
                {
                    return -1;
                }
                byte* blkSrc = entropyArrayData[source - 1];
                entropyArraySize[source - 1] -= curLen;
                entropyArrayData[source - 1] += curLen;
                Buffer.MemoryCopy(blkSrc, dst, dstEnd - dst, curLen);
                dst += curLen;
            }
            leni += incrementLeni;
            arrayLens[arri] = (int)(dst - arrayData[arri]);
        }

        if (indi != numIndexes || leni != numLens)
        {
            return -1;
        }

        for (int k = 0; k < numArraysInFile; k++)
        {
            if (entropyArraySize[k] != 0)
            {
                return -1;
            }
        }

        return (int)(srcEndActual - srcOrg);
    }

    private static bool DecodeBytesCore(ref HuffReader hr, byte* bits2Len, byte* bits2Sym)
    {
        byte* src = hr.Src;
        uint srcBits = hr.SrcBits;
        int srcBitPos = hr.SrcBitPos;

        byte* srcMid = hr.SrcMid;
        uint srcMidBits = hr.SrcMidBits;
        int srcMidBitPos = hr.SrcMidBitPos;

        byte* srcEnd = hr.SrcEnd;
        uint srcEndBits = hr.SrcEndBits;
        int srcEndBitPos = hr.SrcEndBitPos;

        byte* dst = hr.Output;
        byte* dstEnd = hr.OutputEnd;

        if (src > srcMid)
        {
            return false;
        }

        if (hr.SrcEnd - srcMid >= 4 && dstEnd - dst >= 6)
        {
            dstEnd -= 5;
            srcEnd -= 4;

            while (dst < dstEnd && src <= srcMid && srcMid <= srcEnd)
            {
                srcBits |= *(uint*)src << srcBitPos;
                src += (31 - srcBitPos) >> 3;

                srcEndBits |= BinaryPrimitives.ReverseEndianness(*(uint*)srcEnd) << srcEndBitPos;
                srcEnd -= (31 - srcEndBitPos) >> 3;

                srcMidBits |= *(uint*)srcMid << srcMidBitPos;
                srcMid += (31 - srcMidBitPos) >> 3;

                srcBitPos |= 0x18;
                srcEndBitPos |= 0x18;
                srcMidBitPos |= 0x18;

                int k = (int)(srcBits & 0x7FFu);
                int n = bits2Len[k];
                srcBits >>= n;
                srcBitPos -= n;
                dst[0] = bits2Sym[k];

                k = (int)(srcEndBits & 0x7FFu);
                n = bits2Len[k];
                srcEndBits >>= n;
                srcEndBitPos -= n;
                dst[1] = bits2Sym[k];

                k = (int)(srcMidBits & 0x7FFu);
                n = bits2Len[k];
                srcMidBits >>= n;
                srcMidBitPos -= n;
                dst[2] = bits2Sym[k];

                k = (int)(srcBits & 0x7FFu);
                n = bits2Len[k];
                srcBits >>= n;
                srcBitPos -= n;
                dst[3] = bits2Sym[k];

                k = (int)(srcEndBits & 0x7FFu);
                n = bits2Len[k];
                srcEndBits >>= n;
                srcEndBitPos -= n;
                dst[4] = bits2Sym[k];

                k = (int)(srcMidBits & 0x7FFu);
                n = bits2Len[k];
                srcMidBits >>= n;
                srcMidBitPos -= n;
                dst[5] = bits2Sym[k];

                dst += 6;
            }

            dstEnd += 5;

            src -= srcBitPos >> 3;
            srcBitPos &= 7;

            srcEnd += 4 + (srcEndBitPos >> 3);
            srcEndBitPos &= 7;

            srcMid -= srcMidBitPos >> 3;
            srcMidBitPos &= 7;
        }

        for (;;)
        {
            if (dst >= dstEnd)
            {
                break;
            }

            if (srcMid - src <= 1)
            {
                if (srcMid - src == 1)
                {
                    srcBits |= (uint)(*src) << srcBitPos;
                }
            }
            else
            {
                srcBits |= (uint)(*(ushort*)src) << srcBitPos;
            }

            int k = (int)(srcBits & 0x7FFu);
            int n = bits2Len[k];
            srcBitPos -= n;
            srcBits >>= n;
            *dst++ = bits2Sym[k];
            src += (7 - srcBitPos) >> 3;
            srcBitPos &= 7;

            if (dst < dstEnd)
            {
                if (srcEnd - srcMid <= 1)
                {
                    if (srcEnd - srcMid == 1)
                    {
                        srcEndBits |= (uint)(*srcMid) << srcEndBitPos;
                        srcMidBits |= (uint)(*srcMid) << srcMidBitPos;
                    }
                }
                else
                {
                    uint v = *(ushort*)(srcEnd - 2);
                    srcEndBits |= (((v >> 8) | (v << 8)) & 0xffffu) << srcEndBitPos;
                    srcMidBits |= (uint)(*(ushort*)srcMid) << srcMidBitPos;
                }

                n = bits2Len[srcEndBits & 0x7FFu];
                *dst++ = bits2Sym[srcEndBits & 0x7FFu];
                srcEndBitPos -= n;
                srcEndBits >>= n;
                srcEnd -= (7 - srcEndBitPos) >> 3;
                srcEndBitPos &= 7;

                if (dst < dstEnd)
                {
                    n = bits2Len[srcMidBits & 0x7FFu];
                    *dst++ = bits2Sym[srcMidBits & 0x7FFu];
                    srcMidBitPos -= n;
                    srcMidBits >>= n;
                    srcMid += (7 - srcMidBitPos) >> 3;
                    srcMidBitPos &= 7;
                }
            }

            if (src > srcMid || srcMid > srcEnd)
            {
                return false;
            }
        }

        return src == hr.SrcMidOrg && srcEnd == srcMid;
    }

    private static int HuffReadCodeLengthsOld(ref OozBitReader bits, byte* syms, uint* codePrefix)
    {
        if (bits.ReadBitNoRefill() != 0)
        {
            int sym = 0;
            int numSymbols = 0;
            int avgBitsX4 = 32;
            int forcedBits = bits.ReadBitsNoRefill(2);
            uint thresForValidGammaBits = 1u << (31 - (int)(20u >> forcedBits));

            bool skipInitialZeros = bits.ReadBit() != 0;

            do
            {
                if (!skipInitialZeros)
                {
                    if ((bits.Bits & 0xff000000u) == 0)
                    {
                        return -1;
                    }
                    sym += bits.ReadBitsNoRefill(2 * (OozBitOps.CountLeadingZeros(bits.Bits) + 1)) - 2 + 1;
                    if (sym >= 256)
                    {
                        break;
                    }
                }
                skipInitialZeros = false;

                bits.Refill();
                if ((bits.Bits & 0xff000000u) == 0)
                {
                    return -1;
                }
                int n = bits.ReadBitsNoRefill(2 * (OozBitOps.CountLeadingZeros(bits.Bits) + 1)) - 2 + 1;
                if (sym + n > 256)
                {
                    return -1;
                }

                bits.Refill();
                numSymbols += n;
                do
                {
                    if (bits.Bits < thresForValidGammaBits)
                    {
                        return -1;
                    }
                    int lz = OozBitOps.CountLeadingZeros(bits.Bits);
                    int v = bits.ReadBitsNoRefill(lz + forcedBits + 1) + ((lz - 1) << forcedBits);
                    int codelen = (-(v & 1) ^ (v >> 1)) + ((avgBitsX4 + 2) >> 2);
                    if (codelen < 1 || codelen > 11)
                    {
                        return -1;
                    }
                    avgBitsX4 = codelen + ((3 * avgBitsX4 + 2) >> 2);
                    bits.Refill();
                    syms[codePrefix[codelen]++] = (byte)sym++;
                }
                while (--n != 0);
            }
            while (sym != 256);

            return sym == 256 && numSymbols >= 2 ? numSymbols : -1;
        }
        else
        {
            int numSymbols = bits.ReadBitsNoRefill(8);
            if (numSymbols == 0)
            {
                return -1;
            }
            if (numSymbols == 1)
            {
                syms[0] = (byte)bits.ReadBitsNoRefill(8);
            }
            else
            {
                int codelenBits = bits.ReadBitsNoRefill(3);
                if (codelenBits > 4)
                {
                    return -1;
                }
                for (int i = 0; i < numSymbols; i++)
                {
                    bits.Refill();
                    int sym = bits.ReadBitsNoRefill(8);
                    int codelen = bits.ReadBitsNoRefillZero(codelenBits) + 1;
                    if (codelen > 11)
                    {
                        return -1;
                    }
                    syms[codePrefix[codelen]++] = (byte)sym;
                }
            }
            return numSymbols;
        }
    }

    private static int HuffConvertToRanges(HuffRange* range, int numSymbols, int p, byte* symlen, ref OozBitReader bits)
    {
        int numRanges = p >> 1;
        int symIdx = 0;

        if ((p & 1) != 0)
        {
            bits.Refill();
            int v = *symlen++;
            if (v >= 8)
            {
                return -1;
            }
            symIdx = bits.ReadBitsNoRefill(v + 1) + (1 << (v + 1)) - 1;
        }

        int symsUsed = 0;
        for (int i = 0; i < numRanges; i++)
        {
            bits.Refill();
            int v = symlen[0];
            if (v >= 9)
            {
                return -1;
            }
            int num = bits.ReadBitsNoRefillZero(v) + (1 << v);
            v = symlen[1];
            if (v >= 8)
            {
                return -1;
            }
            int space = bits.ReadBitsNoRefill(v + 1) + (1 << (v + 1)) - 1;
            range[i].Symbol = (ushort)symIdx;
            range[i].Num = (ushort)num;
            symsUsed += num;
            symIdx += num + space;
            symlen += 2;
        }

        if (symIdx >= 256 || symsUsed >= numSymbols || symIdx + numSymbols - symsUsed > 256)
        {
            return -1;
        }

        range[numRanges].Symbol = (ushort)symIdx;
        range[numRanges].Num = (ushort)(numSymbols - symsUsed);
        return numRanges + 1;
    }

    private static int HuffReadCodeLengthsNew(ref OozBitReader bits, byte* syms, uint* codePrefix)
    {
        int forcedBits = bits.ReadBitsNoRefill(2);
        int numSymbols = bits.ReadBitsNoRefill(8) + 1;
        int fluff = bits.ReadFluff(numSymbols);

        byte* codeLen = stackalloc byte[512 + 32];
        OozBitReader2 br2 = new()
        {
            BitPos = (uint)((bits.BitPos - 24) & 7),
            PEnd = bits.PEnd,
            P = bits.P - (int)(uint)((24 - bits.BitPos + 7) >> 3)
        };

        if (!OozBitOps.DecodeGolombRiceLengths(codeLen, numSymbols + fluff, ref br2))
        {
            return -1;
        }
        new Span<byte>(codeLen + numSymbols + fluff, 16).Clear();
        if (!OozBitOps.DecodeGolombRiceBits(codeLen, (uint)numSymbols, (uint)forcedBits, ref br2))
        {
            return -1;
        }

        bits.BitPos = 24;
        bits.P = br2.P;
        bits.Bits = 0;
        bits.Refill();
        bits.Bits <<= (int)br2.BitPos;
        bits.BitPos += (int)br2.BitPos;

        uint runningSum = 0x1eu;
        for (int i = 0; i < numSymbols; i++)
        {
            int v = codeLen[i];
            v = -(v & 1) ^ (v >> 1);
            int cl = v + (int)(runningSum >> 2) + 1;
            if (cl < 1 || cl > 11)
            {
                return -1;
            }
            codeLen[i] = (byte)cl;
            runningSum = unchecked(runningSum + (uint)v);
        }

        HuffRange* range = stackalloc HuffRange[128];
        int ranges = HuffConvertToRanges(range, numSymbols, fluff, &codeLen[numSymbols], ref bits);
        if (ranges <= 0)
        {
            return -1;
        }

        byte* cp = codeLen;
        for (int i = 0; i < ranges; i++)
        {
            int sym = range[i].Symbol;
            int n = range[i].Num;
            do
            {
                syms[codePrefix[*cp++]++] = (byte)sym++;
            }
            while (--n != 0);
        }

        return numSymbols;
    }

    private static bool HuffMakeLut(uint* prefixOrg, uint* prefixCur, byte* bits2Len, byte* bits2Sym, byte* syms)
    {
        uint currSlot = 0;
        for (uint i = 1; i < 11; i++)
        {
            uint start = prefixOrg[i];
            uint count = prefixCur[i] - start;
            if (count != 0)
            {
                int stepSize = 1 << (int)(11 - i);
                uint numToSet = count << (int)(11 - i);
                if (currSlot + numToSet > 2048)
                {
                    return false;
                }

                new Span<byte>(bits2Len + currSlot, (int)numToSet).Fill((byte)i);
                byte* p = bits2Sym + currSlot;
                for (uint j = 0; j < count; j++, p += stepSize)
                {
                    new Span<byte>(p, stepSize).Fill(syms[start + j]);
                }
                currSlot += numToSet;
            }
        }

        if (prefixCur[11] - prefixOrg[11] != 0)
        {
            uint numToSet = prefixCur[11] - prefixOrg[11];
            if (currSlot + numToSet > 2048)
            {
                return false;
            }
            new Span<byte>(bits2Len + currSlot, (int)numToSet).Fill(11);
            Buffer.MemoryCopy(&syms[prefixOrg[11]], bits2Sym + currSlot, 2048 - currSlot, numToSet);
            currSlot += numToSet;
        }

        return currSlot == 2048;
    }

    private static int DecodeBytesType12(byte* src, int srcSize, byte* output, int outputSize, int type)
    {
        byte* srcOrg = src;
        byte* srcEnd = src + srcSize;

        OozBitReader bits = new()
        {
            BitPos = 24,
            Bits = 0,
            P = src,
            PEnd = srcEnd
        };
        bits.Refill();

        uint* codePrefixOrg = stackalloc uint[12];
        uint* codePrefix = stackalloc uint[12];
        for (int i = 0; i < 12; i++)
        {
            codePrefixOrg[i] = CodePrefixOrigin[i];
            codePrefix[i] = CodePrefixOrigin[i];
        }

        byte* syms = stackalloc byte[1280];
        int numSyms;
        if (bits.ReadBitNoRefill() == 0)
        {
            numSyms = HuffReadCodeLengthsOld(ref bits, syms, codePrefix);
        }
        else if (bits.ReadBitNoRefill() == 0)
        {
            numSyms = HuffReadCodeLengthsNew(ref bits, syms, codePrefix);
        }
        else
        {
            return -1;
        }

        if (numSyms < 1)
        {
            return -1;
        }

        src = bits.P - ((24 - bits.BitPos) / 8);

        if (numSyms == 1)
        {
            new Span<byte>(output, outputSize).Fill(syms[0]);
            return (int)(src - srcOrg);
        }

        byte* huffBits2Len = stackalloc byte[2048 + 16];
        byte* huffBits2Sym = stackalloc byte[2048 + 16];
        if (!HuffMakeLut(codePrefixOrg, codePrefix, huffBits2Len, huffBits2Sym, syms))
        {
            return -1;
        }

        byte* revBits2Len = stackalloc byte[2048];
        byte* revBits2Sym = stackalloc byte[2048];
        OozBitOps.ReverseBitsArray2048(huffBits2Len, revBits2Len);
        OozBitOps.ReverseBitsArray2048(huffBits2Sym, revBits2Sym);

        if (type == 1)
        {
            if (src + 3 > srcEnd)
            {
                return -1;
            }
            uint splitMid = *(ushort*)src;
            src += 2;
            HuffReader hr = new()
            {
                Output = output,
                OutputEnd = output + outputSize,
                Src = src,
                SrcEnd = srcEnd,
                SrcMidOrg = src + splitMid,
                SrcMid = src + splitMid
            };
            if (!DecodeBytesCore(ref hr, revBits2Len, revBits2Sym))
            {
                return -1;
            }
        }
        else
        {
            if (src + 6 > srcEnd)
            {
                return -1;
            }
            int halfOutputSize = (outputSize + 1) >> 1;
            uint splitMid = *(uint*)src & 0xFFFFFFu;
            src += 3;
            if (splitMid > (ulong)(srcEnd - src))
            {
                return -1;
            }
            byte* srcMid = src + splitMid;
            uint splitLeft = *(ushort*)src;
            src += 2;
            if (srcMid - src < splitLeft + 2 || srcEnd - srcMid < 3)
            {
                return -1;
            }
            uint splitRight = *(ushort*)srcMid;
            if (srcEnd - (srcMid + 2) < splitRight + 2)
            {
                return -1;
            }

            HuffReader hr = new()
            {
                Output = output,
                OutputEnd = output + halfOutputSize,
                Src = src,
                SrcEnd = srcMid,
                SrcMidOrg = src + splitLeft,
                SrcMid = src + splitLeft
            };
            if (!DecodeBytesCore(ref hr, revBits2Len, revBits2Sym))
            {
                return -1;
            }

            hr = new HuffReader
            {
                Output = output + halfOutputSize,
                OutputEnd = output + outputSize,
                Src = srcMid + 2,
                SrcEnd = srcEnd,
                SrcMidOrg = srcMid + 2 + splitRight,
                SrcMid = srcMid + 2 + splitRight
            };
            if (!DecodeBytesCore(ref hr, revBits2Len, revBits2Sym))
            {
                return -1;
            }
        }

        return srcSize;
    }

    private static int DecodeRecursive(byte* src, int srcSize, byte* output, int outputSize, byte* scratch, byte* scratchEnd)
    {
        byte* srcOrg = src;
        byte* outputEnd = output + outputSize;
        byte* srcEnd = src + srcSize;

        if (srcSize < 6)
        {
            return -1;
        }

        int n = src[0] & 0x7f;
        if (n < 2)
        {
            return -1;
        }

        if ((src[0] & 0x80) == 0)
        {
            src++;
            do
            {
                int dec = DecodeBytes(ref output, src, srcEnd, out int decodedSize, outputEnd - output, true, scratch, scratchEnd);
                if (dec < 0)
                {
                    return -1;
                }
                output += decodedSize;
                src += dec;
            }
            while (--n != 0);

            if (output != outputEnd)
            {
                return -1;
            }
            return (int)(src - srcOrg);
        }
        else
        {
            byte* arrayData = null;
            int arrayLen = 0;
            int dec = DecodeMultiArray(src, srcEnd, output, outputEnd, &arrayData, &arrayLen, 1, out int decodedSize, true, scratch, scratchEnd);
            if (dec < 0)
            {
                return -1;
            }
            output += decodedSize;
            if (output != outputEnd)
            {
                return -1;
            }
            return dec;
        }
    }

    private static int DecodeRle(byte* src, int srcSize, byte* dst, int dstSize, byte* scratch, byte* scratchEnd)
    {
        if (srcSize <= 1)
        {
            if (srcSize != 1)
            {
                return -1;
            }
            new Span<byte>(dst, dstSize).Fill(src[0]);
            return 1;
        }

        byte* dstEnd = dst + dstSize;
        byte* cmdPtr = src + 1;
        byte* cmdPtrEnd = src + srcSize;

        if (src[0] != 0)
        {
            byte* dstPtr = scratch;
            int n = DecodeBytes(ref dstPtr, src, src + srcSize, out int decSize, scratchEnd - scratch, true, scratch, scratchEnd);
            if (n <= 0)
            {
                return -1;
            }
            int cmdLen = srcSize - n + decSize;
            if (cmdLen > scratchEnd - scratch)
            {
                return -1;
            }
            Buffer.MemoryCopy(src + n, dstPtr + decSize, scratchEnd - (dstPtr + decSize), srcSize - n);
            cmdPtr = dstPtr;
            cmdPtrEnd = dstPtr + cmdLen;
        }

        byte rleByte = 0;

        while (cmdPtr < cmdPtrEnd)
        {
            uint cmd = cmdPtrEnd[-1];
            if (unchecked(cmd - 1u) >= 0x2fu)
            {
                cmdPtrEnd--;
                uint bytesToCopy = (~cmd) & 0xFu;
                uint bytesToRle = cmd >> 4;
                if ((ulong)(dstEnd - dst) < bytesToCopy + bytesToRle || (ulong)(cmdPtrEnd - cmdPtr) < bytesToCopy)
                {
                    return -1;
                }
                if (bytesToCopy != 0)
                {
                    Buffer.MemoryCopy(cmdPtr, dst, dstEnd - dst, bytesToCopy);
                    cmdPtr += bytesToCopy;
                    dst += bytesToCopy;
                }
                if (bytesToRle != 0)
                {
                    new Span<byte>(dst, (int)bytesToRle).Fill(rleByte);
                    dst += bytesToRle;
                }
            }
            else if (cmd >= 0x10)
            {
                uint data = (uint)(*(ushort*)(cmdPtrEnd - 2) - 4096);
                cmdPtrEnd -= 2;
                uint bytesToCopy = data & 0x3Fu;
                uint bytesToRle = data >> 6;
                if ((ulong)(dstEnd - dst) < bytesToCopy + bytesToRle || (ulong)(cmdPtrEnd - cmdPtr) < bytesToCopy)
                {
                    return -1;
                }
                if (bytesToCopy != 0)
                {
                    Buffer.MemoryCopy(cmdPtr, dst, dstEnd - dst, bytesToCopy);
                    cmdPtr += bytesToCopy;
                    dst += bytesToCopy;
                }
                if (bytesToRle != 0)
                {
                    new Span<byte>(dst, (int)bytesToRle).Fill(rleByte);
                    dst += bytesToRle;
                }
            }
            else if (cmd == 1)
            {
                rleByte = *cmdPtr++;
                cmdPtrEnd--;
            }
            else if (cmd >= 9)
            {
                uint bytesToRle = (uint)(*(ushort*)(cmdPtrEnd - 2) - 0x8ff) * 128u;
                cmdPtrEnd -= 2;
                if ((ulong)(dstEnd - dst) < bytesToRle)
                {
                    return -1;
                }
                new Span<byte>(dst, (int)bytesToRle).Fill(rleByte);
                dst += bytesToRle;
            }
            else
            {
                uint bytesToCopy = (uint)(*(ushort*)(cmdPtrEnd - 2) - 511) * 64u;
                cmdPtrEnd -= 2;
                if ((ulong)(cmdPtrEnd - cmdPtr) < bytesToCopy || (ulong)(dstEnd - dst) < bytesToCopy)
                {
                    return -1;
                }
                Buffer.MemoryCopy(cmdPtr, dst, dstEnd - dst, bytesToCopy);
                dst += bytesToCopy;
                cmdPtr += bytesToCopy;
            }
        }

        if (cmdPtrEnd != cmdPtr || dst != dstEnd)
        {
            return -1;
        }

        return srcSize;
    }

    private static void SimpleSortByte(byte* p, byte* pEnd)
    {
        if (p == pEnd) return;
        for (byte* lp = p + 1; lp != pEnd; lp++)
        {
            byte t = lp[0];
            byte* rp = lp;
            for (; rp > p && t < rp[-1]; rp--)
            {
                rp[0] = rp[-1];
            }
            rp[0] = t;
        }
    }

    private static void SimpleSortUInt(uint* p, uint* pEnd)
    {
        if (p == pEnd) return;
        for (uint* lp = p + 1; lp != pEnd; lp++)
        {
            uint t = lp[0];
            uint* rp = lp;
            for (; rp > p && t < rp[-1]; rp--)
            {
                rp[0] = rp[-1];
            }
            rp[0] = t;
        }
    }

    private static bool TansDecodeTable(ref OozBitReader bits, int lBits, byte* aBuf, uint* bBuf, out uint aUsed, out uint bUsed)
    {
        aUsed = 0;
        bUsed = 0;
        bits.Refill();

        if (bits.ReadBitNoRefill() != 0)
        {
            int q = bits.ReadBitsNoRefill(3);
            int numSymbols = bits.ReadBitsNoRefill(8) + 1;
            if (numSymbols < 2)
            {
                return false;
            }

            int fluff = bits.ReadFluff(numSymbols);
            int totalRiceValues = fluff + numSymbols;
            byte* rice = stackalloc byte[512 + 32];
            OozBitReader2 br2 = new()
            {
                P = bits.P - (int)((uint)(24 - bits.BitPos + 7) >> 3),
                PEnd = bits.PEnd,
                BitPos = (uint)((bits.BitPos - 24) & 7)
            };

            if (!OozBitOps.DecodeGolombRiceLengths(rice, totalRiceValues, ref br2))
            {
                return false;
            }
            new Span<byte>(rice + totalRiceValues, 16).Clear();

            bits.BitPos = 24;
            bits.P = br2.P;
            bits.Bits = 0;
            bits.Refill();
            bits.Bits <<= (int)br2.BitPos;
            bits.BitPos += (int)br2.BitPos;

            HuffRange* range = stackalloc HuffRange[133];
            int rangeCount = HuffConvertToRanges(range, numSymbols, fluff, &rice[numSymbols], ref bits);
            if (rangeCount < 0)
            {
                return false;
            }

            bits.Refill();

            uint l = 1u << lBits;
            byte* curRicePtr = rice;
            int average = 6;
            int someSum = 0;
            byte* tansA = aBuf;
            uint* tansB = bBuf;

            for (int ri = 0; ri < rangeCount; ri++)
            {
                int symbol = range[ri].Symbol;
                int num = range[ri].Num;
                do
                {
                    bits.Refill();
                    int nExtra = q + *curRicePtr++;
                    if (nExtra > 15)
                    {
                        return false;
                    }
                    int v = bits.ReadBitsNoRefillZero(nExtra) + (1 << nExtra) - (1 << q);
                    int avgDiv4 = average >> 2;
                    int limit = 2 * avgDiv4;
                    if (v <= limit)
                    {
                        v = avgDiv4 + (-(v & 1) ^ (int)((uint)v >> 1));
                    }
                    if (limit > v)
                    {
                        limit = v;
                    }
                    v += 1;
                    average += limit - avgDiv4;
                    *tansA = (byte)symbol;
                    *tansB = (uint)((symbol << 16) + v);
                    if (v == 1) tansA++;
                    if (v >= 2) tansB++;
                    someSum += v;
                    symbol += 1;
                }
                while (--num != 0);
            }

            aUsed = (uint)(tansA - aBuf);
            bUsed = (uint)(tansB - bBuf);
            return someSum == (int)l;
        }
        else
        {
            byte* seen = stackalloc byte[256];
            new Span<byte>(seen, 256).Clear();
            uint l = 1u << lBits;

            int count = bits.ReadBitsNoRefill(3) + 1;
            int bitsPerSym = (int)OozBitOps.Bsr((uint)lBits) + 1;
            int maxDeltaBits = bits.ReadBitsNoRefill(bitsPerSym);
            if (maxDeltaBits == 0 || maxDeltaBits > lBits)
            {
                return false;
            }

            byte* tansA = aBuf;
            uint* tansB = bBuf;
            int weight = 0;
            int totalWeights = 0;

            do
            {
                bits.Refill();
                int sym = bits.ReadBitsNoRefill(8);
                if (seen[sym] != 0)
                {
                    return false;
                }
                int delta = bits.ReadBitsNoRefill(maxDeltaBits);
                weight += delta;
                if (weight == 0)
                {
                    return false;
                }
                seen[sym] = 1;
                if (weight == 1)
                {
                    *tansA++ = (byte)sym;
                }
                else
                {
                    *tansB++ = (uint)((sym << 16) + weight);
                }
                totalWeights += weight;
            }
            while (--count != 0);

            bits.Refill();
            int lastSym = bits.ReadBitsNoRefill(8);
            if (seen[lastSym] != 0)
            {
                return false;
            }

            int rem = (int)l - totalWeights;
            if (rem < weight || rem <= 1)
            {
                return false;
            }

            *tansB++ = (uint)((lastSym << 16) + rem);
            aUsed = (uint)(tansA - aBuf);
            bUsed = (uint)(tansB - bBuf);

            SimpleSortByte(aBuf, tansA);
            SimpleSortUInt(bBuf, tansB);
            return true;
        }
    }

    private static void TansInitLut(byte* aBuf, uint aUsed, uint* bBuf, uint bUsed, int lBits, TansLutEnt* lut)
    {
        TansLutEnt** pointers = stackalloc TansLutEnt*[4];
        int l = 1 << lBits;
        uint slotsLeftToAlloc = (uint)l - aUsed;

        uint sa = slotsLeftToAlloc >> 2;
        pointers[0] = lut;
        uint sb = sa + ((slotsLeftToAlloc & 3u) > 0 ? 1u : 0u);
        pointers[1] = lut + sb;
        sb += sa + ((slotsLeftToAlloc & 3u) > 1 ? 1u : 0u);
        pointers[2] = lut + sb;
        sb += sa + ((slotsLeftToAlloc & 3u) > 2 ? 1u : 0u);
        pointers[3] = lut + sb;

        TansLutEnt* lutSingles = lut + slotsLeftToAlloc;
        TansLutEnt singleTemplate = new()
        {
            W = 0,
            BitsX = (byte)lBits,
            X = (1u << lBits) - 1u
        };
        for (int i = 0; i < (int)aUsed; i++)
        {
            lutSingles[i] = singleTemplate;
            lutSingles[i].Symbol = aBuf[i];
        }

        int weightsSum = 0;
        for (int i = 0; i < (int)bUsed; i++)
        {
            int weight = (int)(bBuf[i] & 0xffffu);
            byte symbol = (byte)(bBuf[i] >> 16);
            if (weight > 4)
            {
                int symBits = (int)OozBitOps.Bsr((uint)weight);
                int z = lBits - symBits;
                TansLutEnt le = new()
                {
                    Symbol = symbol,
                    BitsX = (byte)z,
                    X = (1u << z) - 1u,
                    W = (ushort)((l - 1) & (weight << z))
                };
                int whatToAdd = 1 << z;
                int x = (1 << (symBits + 1)) - weight;

                for (int j = 0; j < 4; j++)
                {
                    TansLutEnt* dst = pointers[j];
                    int y = (weight + ((weightsSum - j - 1) & 3)) >> 2;
                    if (x >= y)
                    {
                        for (int n = y; n != 0; n--)
                        {
                            *dst++ = le;
                            le.W = (ushort)(le.W + whatToAdd);
                        }
                        x -= y;
                    }
                    else
                    {
                        for (int n = x; n != 0; n--)
                        {
                            *dst++ = le;
                            le.W = (ushort)(le.W + whatToAdd);
                        }
                        z--;
                        whatToAdd >>= 1;
                        le.BitsX = (byte)z;
                        le.W = 0;
                        le.X >>= 1;
                        for (int n = y - x; n != 0; n--)
                        {
                            *dst++ = le;
                            le.W = (ushort)(le.W + whatToAdd);
                        }
                        x = weight;
                    }
                    pointers[j] = dst;
                }
            }
            else
            {
                uint bits = ((1u << weight) - 1u) << (weightsSum & 3);
                bits |= bits >> 4;
                int n = weight;
                int ww = weight;
                do
                {
                    uint idx = OozBitOps.Bsf(bits);
                    bits &= bits - 1;
                    TansLutEnt* dst = pointers[idx]++;
                    dst->Symbol = symbol;
                    int weightBits = (int)OozBitOps.Bsr((uint)ww);
                    int shift = lBits - weightBits;
                    dst->BitsX = (byte)shift;
                    dst->X = (1u << shift) - 1u;
                    dst->W = (ushort)((l - 1) & (ww++ << shift));
                }
                while (--n != 0);
            }
            weightsSum += weight;
        }
    }

    private static bool TansDecode(ref TansDecoderParams p)
    {
        TansLutEnt* lut = p.Lut;
        byte* dst = p.Dst;
        byte* dstEnd = p.DstEnd;
        byte* ptrF = p.PtrF;
        byte* ptrB = p.PtrB;
        uint bitsF = p.BitsF;
        uint bitsB = p.BitsB;
        int bitPosF = p.BitPosF;
        int bitPosB = p.BitPosB;
        uint state0 = p.State0;
        uint state1 = p.State1;
        uint state2 = p.State2;
        uint state3 = p.State3;
        uint state4 = p.State4;

        if (ptrF > ptrB)
        {
            return false;
        }

        if (dst < dstEnd)
        {
            for (;;)
            {
                bitsF |= *(uint*)ptrF << bitPosF;
                ptrF += (31 - bitPosF) >> 3;
                bitPosF |= 24;

                TansLutEnt* e = &lut[state0];
                *dst++ = e->Symbol;
                bitPosF -= e->BitsX;
                state0 = (bitsF & e->X) + e->W;
                bitsF >>= e->BitsX;
                if (dst >= dstEnd) break;

                e = &lut[state1];
                *dst++ = e->Symbol;
                bitPosF -= e->BitsX;
                state1 = (bitsF & e->X) + e->W;
                bitsF >>= e->BitsX;
                if (dst >= dstEnd) break;

                bitsF |= *(uint*)ptrF << bitPosF;
                ptrF += (31 - bitPosF) >> 3;
                bitPosF |= 24;

                e = &lut[state2];
                *dst++ = e->Symbol;
                bitPosF -= e->BitsX;
                state2 = (bitsF & e->X) + e->W;
                bitsF >>= e->BitsX;
                if (dst >= dstEnd) break;

                e = &lut[state3];
                *dst++ = e->Symbol;
                bitPosF -= e->BitsX;
                state3 = (bitsF & e->X) + e->W;
                bitsF >>= e->BitsX;
                if (dst >= dstEnd) break;

                bitsF |= *(uint*)ptrF << bitPosF;
                ptrF += (31 - bitPosF) >> 3;
                bitPosF |= 24;

                e = &lut[state4];
                *dst++ = e->Symbol;
                bitPosF -= e->BitsX;
                state4 = (bitsF & e->X) + e->W;
                bitsF >>= e->BitsX;
                if (dst >= dstEnd) break;

                bitsB |= BinaryPrimitives.ReverseEndianness(((uint*)ptrB)[-1]) << bitPosB;
                ptrB -= (31 - bitPosB) >> 3;
                bitPosB |= 24;

                e = &lut[state0];
                *dst++ = e->Symbol;
                bitPosB -= e->BitsX;
                state0 = (bitsB & e->X) + e->W;
                bitsB >>= e->BitsX;
                if (dst >= dstEnd) break;

                e = &lut[state1];
                *dst++ = e->Symbol;
                bitPosB -= e->BitsX;
                state1 = (bitsB & e->X) + e->W;
                bitsB >>= e->BitsX;
                if (dst >= dstEnd) break;

                bitsB |= BinaryPrimitives.ReverseEndianness(((uint*)ptrB)[-1]) << bitPosB;
                ptrB -= (31 - bitPosB) >> 3;
                bitPosB |= 24;

                e = &lut[state2];
                *dst++ = e->Symbol;
                bitPosB -= e->BitsX;
                state2 = (bitsB & e->X) + e->W;
                bitsB >>= e->BitsX;
                if (dst >= dstEnd) break;

                e = &lut[state3];
                *dst++ = e->Symbol;
                bitPosB -= e->BitsX;
                state3 = (bitsB & e->X) + e->W;
                bitsB >>= e->BitsX;
                if (dst >= dstEnd) break;

                bitsB |= BinaryPrimitives.ReverseEndianness(((uint*)ptrB)[-1]) << bitPosB;
                ptrB -= (31 - bitPosB) >> 3;
                bitPosB |= 24;

                e = &lut[state4];
                *dst++ = e->Symbol;
                bitPosB -= e->BitsX;
                state4 = (bitsB & e->X) + e->W;
                bitsB >>= e->BitsX;
                if (dst >= dstEnd) break;
            }
        }

        if (ptrB - ptrF + (bitPosF >> 3) + (bitPosB >> 3) != 0)
        {
            return false;
        }

        uint statesOr = state0 | state1 | state2 | state3 | state4;
        if ((statesOr & ~0xFFu) != 0)
        {
            return false;
        }

        dstEnd[0] = (byte)state0;
        dstEnd[1] = (byte)state1;
        dstEnd[2] = (byte)state2;
        dstEnd[3] = (byte)state3;
        dstEnd[4] = (byte)state4;
        return true;
    }

    private static int DecodeTans(byte* src, int srcSize, byte* dst, int dstSize, byte* scratch, byte* scratchEnd)
    {
        if (srcSize < 8 || dstSize < 5)
        {
            return -1;
        }

        byte* srcEnd = src + srcSize;
        OozBitReader br = new()
        {
            BitPos = 24,
            Bits = 0,
            P = src,
            PEnd = srcEnd
        };
        br.Refill();

        if (br.ReadBitNoRefill() != 0)
        {
            return -1;
        }

        int lBits = br.ReadBitsNoRefill(2) + 8;
        byte* aBuf = stackalloc byte[256];
        uint* bBuf = stackalloc uint[256];
        if (!TansDecodeTable(ref br, lBits, aBuf, bBuf, out uint aUsed, out uint bUsed))
        {
            return -1;
        }

        src = br.P - (24 - br.BitPos) / 8;
        if (src >= srcEnd)
        {
            return -1;
        }

        uint lutSpaceRequired = (uint)(((sizeof(TansLutEnt) << lBits) + 15) & ~15);
        if (lutSpaceRequired > (ulong)(scratchEnd - scratch))
        {
            return -1;
        }

        TansLutEnt* lut = (TansLutEnt*)OozBitOps.AlignPointer(scratch, 16);
        TansInitLut(aBuf, aUsed, bBuf, bUsed, lBits, lut);

        uint lMask = (1u << lBits) - 1u;
        uint bitsF = *(uint*)src;
        src += 4;
        uint bitsB = BinaryPrimitives.ReverseEndianness(*(uint*)(srcEnd - 4));
        srcEnd -= 4;
        int bitPosF = 32;
        int bitPosB = 32;

        TansDecoderParams p = new()
        {
            Lut = lut,
            Dst = dst,
            DstEnd = dst + dstSize - 5,
            State0 = bitsF & lMask,
            State1 = bitsB & lMask
        };
        bitsF >>= lBits; bitPosF -= lBits;
        bitsB >>= lBits; bitPosB -= lBits;

        p.State2 = bitsF & lMask;
        p.State3 = bitsB & lMask;
        bitsF >>= lBits; bitPosF -= lBits;
        bitsB >>= lBits; bitPosB -= lBits;

        bitsF |= *(uint*)src << bitPosF;
        src += (31 - bitPosF) >> 3;
        bitPosF |= 24;

        p.State4 = bitsF & lMask;
        bitsF >>= lBits; bitPosF -= lBits;

        p.BitsF = bitsF;
        p.PtrF = src - (bitPosF >> 3);
        p.BitPosF = bitPosF & 7;

        p.BitsB = bitsB;
        p.PtrB = srcEnd + (bitPosB >> 3);
        p.BitPosB = bitPosB & 7;

        if (!TansDecode(ref p))
        {
            return -1;
        }

        return srcSize;
    }
}
