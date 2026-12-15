using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Poe2CnPatcher.Core.Bundles;

internal unsafe struct OozBitReader
{
    public byte* P;
    public byte* PEnd;
    public uint Bits;
    public int BitPos;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Refill()
    {
        while (BitPos > 0)
        {
            Bits |= (uint)(P < PEnd ? *P : 0) << BitPos;
            BitPos -= 8;
            P++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RefillBackwards()
    {
        while (BitPos > 0)
        {
            P--;
            Bits |= (uint)(P >= PEnd ? *P : 0) << BitPos;
            BitPos -= 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadBit()
    {
        Refill();
        int r = (int)(Bits >> 31);
        Bits <<= 1;
        BitPos += 1;
        return r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadBitNoRefill()
    {
        int r = (int)(Bits >> 31);
        Bits <<= 1;
        BitPos += 1;
        return r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadBitsNoRefill(int n)
    {
        int r = (int)(Bits >> (32 - n));
        Bits <<= n;
        BitPos += n;
        return r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadBitsNoRefillZero(int n)
    {
        int r = (int)((Bits >> 1) >> (31 - n));
        Bits <<= n;
        BitPos += n;
        return r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadMoreThan24Bits(int n)
    {
        uint rv;
        if (n <= 24)
        {
            rv = (uint)ReadBitsNoRefillZero(n);
        }
        else
        {
            rv = (uint)ReadBitsNoRefill(24) << (n - 24);
            Refill();
            rv += (uint)ReadBitsNoRefill(n - 24);
        }
        Refill();
        return rv;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadMoreThan24BitsB(int n)
    {
        uint rv;
        if (n <= 24)
        {
            rv = (uint)ReadBitsNoRefillZero(n);
        }
        else
        {
            rv = (uint)ReadBitsNoRefill(24) << (n - 24);
            RefillBackwards();
            rv += (uint)ReadBitsNoRefill(n - 24);
        }
        RefillBackwards();
        return rv;
    }

    public int ReadFluff(int numSymbols)
    {
        if (numSymbols == 256)
        {
            return 0;
        }

        int x = 257 - numSymbols;
        if (x > numSymbols)
        {
            x = numSymbols;
        }

        x *= 2;
        int y = (int)OozBitOps.Bsr((uint)(x - 1)) + 1;

        uint v = Bits >> (32 - y);
        uint z = (1u << y) - (uint)x;

        if ((v >> 1) >= z)
        {
            Bits <<= y;
            BitPos += y;
            return (int)(v - z);
        }

        Bits <<= y - 1;
        BitPos += y - 1;
        return (int)(v >> 1);
    }

    public uint ReadDistance(uint v)
    {
        uint rv;
        if (v < 0xF0)
        {
            int n = (int)(v >> 4) + 4;
            uint w = BitOperations.RotateLeft(Bits | 1u, n);
            BitPos += n;
            uint m = (2u << n) - 1u;
            Bits = w & ~m;
            rv = ((w & m) << 4) + (v & 0xFu) - 248u;
        }
        else
        {
            int n = (int)(v - 0xF0u) + 4;
            uint w = BitOperations.RotateLeft(Bits | 1u, n);
            BitPos += n;
            uint m = (2u << n) - 1u;
            Bits = w & ~m;
            rv = 8322816u + ((w & m) << 12);
            Refill();
            rv += Bits >> 20;
            BitPos += 12;
            Bits <<= 12;
        }
        Refill();
        return rv;
    }

    public uint ReadDistanceB(uint v)
    {
        uint rv;
        if (v < 0xF0)
        {
            int n = (int)(v >> 4) + 4;
            uint w = BitOperations.RotateLeft(Bits | 1u, n);
            BitPos += n;
            uint m = (2u << n) - 1u;
            Bits = w & ~m;
            rv = ((w & m) << 4) + (v & 0xFu) - 248u;
        }
        else
        {
            int n = (int)(v - 0xF0u) + 4;
            uint w = BitOperations.RotateLeft(Bits | 1u, n);
            BitPos += n;
            uint m = (2u << n) - 1u;
            Bits = w & ~m;
            rv = 8322816u + ((w & m) << 12);
            RefillBackwards();
            rv += Bits >> 20;
            BitPos += 12;
            Bits <<= 12;
        }
        RefillBackwards();
        return rv;
    }

    public bool ReadLength(out uint v)
    {
        int n = BitOperations.LeadingZeroCount(Bits);
        if (n > 12)
        {
            v = 0;
            return false;
        }

        BitPos += n;
        Bits <<= n;
        Refill();
        n += 7;
        BitPos += n;
        v = (Bits >> (32 - n)) - 64u;
        Bits <<= n;
        Refill();
        return true;
    }

    public bool ReadLengthB(out uint v)
    {
        int n = BitOperations.LeadingZeroCount(Bits);
        if (n > 12)
        {
            v = 0;
            return false;
        }

        BitPos += n;
        Bits <<= n;
        RefillBackwards();
        n += 7;
        BitPos += n;
        v = (Bits >> (32 - n)) - 64u;
        Bits <<= n;
        RefillBackwards();
        return true;
    }
}

internal unsafe struct OozBitReader2
{
    public byte* P;
    public byte* PEnd;
    public uint BitPos;
}

internal static unsafe class OozBitOps
{
    private static readonly uint[] RiceCodeBits2Value =
    [
        0x80000000, 0x00000007, 0x10000006, 0x00000006, 0x20000005, 0x00000105, 0x10000005, 0x00000005,
        0x30000004, 0x00000204, 0x10000104, 0x00000104, 0x20000004, 0x00010004, 0x10000004, 0x00000004,
        0x40000003, 0x00000303, 0x10000203, 0x00000203, 0x20000103, 0x00010103, 0x10000103, 0x00000103,
        0x30000003, 0x00020003, 0x10010003, 0x00010003, 0x20000003, 0x01000003, 0x10000003, 0x00000003,
        0x50000002, 0x00000402, 0x10000302, 0x00000302, 0x20000202, 0x00010202, 0x10000202, 0x00000202,
        0x30000102, 0x00020102, 0x10010102, 0x00010102, 0x20000102, 0x01000102, 0x10000102, 0x00000102,
        0x40000002, 0x00030002, 0x10020002, 0x00020002, 0x20010002, 0x01010002, 0x10010002, 0x00010002,
        0x30000002, 0x02000002, 0x11000002, 0x01000002, 0x20000002, 0x00000012, 0x10000002, 0x00000002,
        0x60000001, 0x00000501, 0x10000401, 0x00000401, 0x20000301, 0x00010301, 0x10000301, 0x00000301,
        0x30000201, 0x00020201, 0x10010201, 0x00010201, 0x20000201, 0x01000201, 0x10000201, 0x00000201,
        0x40000101, 0x00030101, 0x10020101, 0x00020101, 0x20010101, 0x01010101, 0x10010101, 0x00010101,
        0x30000101, 0x02000101, 0x11000101, 0x01000101, 0x20000101, 0x00000111, 0x10000101, 0x00000101,
        0x50000001, 0x00040001, 0x10030001, 0x00030001, 0x20020001, 0x01020001, 0x10020001, 0x00020001,
        0x30010001, 0x02010001, 0x11010001, 0x01010001, 0x20010001, 0x00010011, 0x10010001, 0x00010001,
        0x40000001, 0x03000001, 0x12000001, 0x02000001, 0x21000001, 0x01000011, 0x11000001, 0x01000001,
        0x30000001, 0x00000021, 0x10000011, 0x00000011, 0x20000001, 0x00001001, 0x10000001, 0x00000001,
        0x70000000, 0x00000600, 0x10000500, 0x00000500, 0x20000400, 0x00010400, 0x10000400, 0x00000400,
        0x30000300, 0x00020300, 0x10010300, 0x00010300, 0x20000300, 0x01000300, 0x10000300, 0x00000300,
        0x40000200, 0x00030200, 0x10020200, 0x00020200, 0x20010200, 0x01010200, 0x10010200, 0x00010200,
        0x30000200, 0x02000200, 0x11000200, 0x01000200, 0x20000200, 0x00000210, 0x10000200, 0x00000200,
        0x50000100, 0x00040100, 0x10030100, 0x00030100, 0x20020100, 0x01020100, 0x10020100, 0x00020100,
        0x30010100, 0x02010100, 0x11010100, 0x01010100, 0x20010100, 0x00010110, 0x10010100, 0x00010100,
        0x40000100, 0x03000100, 0x12000100, 0x02000100, 0x21000100, 0x01000110, 0x11000100, 0x01000100,
        0x30000100, 0x00000120, 0x10000110, 0x00000110, 0x20000100, 0x00001100, 0x10000100, 0x00000100,
        0x60000000, 0x00050000, 0x10040000, 0x00040000, 0x20030000, 0x01030000, 0x10030000, 0x00030000,
        0x30020000, 0x02020000, 0x11020000, 0x01020000, 0x20020000, 0x00020010, 0x10020000, 0x00020000,
        0x40010000, 0x03010000, 0x12010000, 0x02010000, 0x21010000, 0x01010010, 0x11010000, 0x01010000,
        0x30010000, 0x00010020, 0x10010010, 0x00010010, 0x20010000, 0x00011000, 0x10010000, 0x00010000,
        0x50000000, 0x04000000, 0x13000000, 0x03000000, 0x22000000, 0x02000010, 0x12000000, 0x02000000,
        0x31000000, 0x01000020, 0x11000010, 0x01000010, 0x21000000, 0x01001000, 0x11000000, 0x01000000,
        0x40000000, 0x00000030, 0x10000020, 0x00000020, 0x20000010, 0x00001010, 0x10000010, 0x00000010,
        0x30000000, 0x00002000, 0x10001000, 0x00001000, 0x20000000, 0x00100000, 0x10000000, 0x00000000
    ];

    private static readonly byte[] RiceCodeBits2Len =
    [
        0, 1, 1, 2, 1, 2, 2, 3, 1, 2, 2, 3, 2, 3, 3, 4, 1, 2, 2, 3, 2, 3, 3, 4, 2, 3, 3, 4, 3, 4, 4, 5,
        1, 2, 2, 3, 2, 3, 3, 4, 2, 3, 3, 4, 3, 4, 4, 5, 2, 3, 3, 4, 3, 4, 4, 5, 3, 4, 4, 5, 4, 5, 5, 6,
        1, 2, 2, 3, 2, 3, 3, 4, 2, 3, 3, 4, 3, 4, 4, 5, 2, 3, 3, 4, 3, 4, 4, 5, 3, 4, 4, 5, 4, 5, 5, 6,
        2, 3, 3, 4, 3, 4, 4, 5, 3, 4, 4, 5, 4, 5, 5, 6, 3, 4, 4, 5, 4, 5, 5, 6, 4, 5, 5, 6, 5, 6, 6, 7,
        1, 2, 2, 3, 2, 3, 3, 4, 2, 3, 3, 4, 3, 4, 4, 5, 2, 3, 3, 4, 3, 4, 4, 5, 3, 4, 4, 5, 4, 5, 5, 6,
        2, 3, 3, 4, 3, 4, 4, 5, 3, 4, 4, 5, 4, 5, 5, 6, 3, 4, 4, 5, 4, 5, 5, 6, 4, 5, 5, 6, 5, 6, 6, 7,
        2, 3, 3, 4, 3, 4, 4, 5, 3, 4, 4, 5, 4, 5, 5, 6, 3, 4, 4, 5, 4, 5, 5, 6, 4, 5, 5, 6, 5, 6, 6, 7,
        3, 4, 4, 5, 4, 5, 5, 6, 4, 5, 5, 6, 5, 6, 6, 7, 4, 5, 5, 6, 5, 6, 6, 7, 5, 6, 6, 7, 6, 7, 7, 8
    ];

    internal static readonly uint[] BitMasks =
    [
        0x1, 0x3, 0x7, 0xf, 0x1f, 0x3f, 0x7f, 0xff,
        0x1ff, 0x3ff, 0x7ff, 0xfff, 0x1fff, 0x3fff, 0x7fff, 0xffff,
        0x1ffff, 0x3ffff, 0x7ffff, 0xfffff, 0x1fffff, 0x3fffff, 0x7fffff,
        0xffffff, 0x1ffffff, 0x3ffffff, 0x7ffffff, 0xfffffff, 0x1fffffff, 0x3fffffff, 0x7fffffff, 0xffffffff
    ];

    private static readonly ushort[] Rev11Lut = BuildRev11Lut();

    private static ushort[] BuildRev11Lut()
    {
        ushort[] table = new ushort[2048];
        for (int i = 0; i < 2048; i++)
        {
            int v = i;
            int rev = 0;
            for (int b = 0; b < 11; b++)
            {
                rev = (rev << 1) | (v & 1);
                v >>= 1;
            }
            table[i] = (ushort)rev;
        }
        return table;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Bsr(uint x) => (uint)(31 - BitOperations.LeadingZeroCount(x));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Bsf(uint x) => (uint)BitOperations.TrailingZeroCount(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CountLeadingZeros(uint x) => BitOperations.LeadingZeroCount(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* AlignPointer(byte* p, nuint align)
        => (byte*)(((nuint)p + (align - 1)) & ~(align - 1));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Copy64(byte* dst, byte* src)
        => *(ulong*)dst = *(ulong*)src;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Copy64Bytes(byte* dst, byte* src)
    {
        Unsafe.CopyBlockUnaligned(dst, src, 64);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Copy64Add(byte* dst, byte* src, byte* addend)
    {
        Vector64<byte> a = Vector64.Create(*(ulong*)src).AsByte();
        Vector64<byte> b = Vector64.Create(*(ulong*)addend).AsByte();
        *(ulong*)dst = (a + b).AsUInt64().ToScalar();
    }

    public static void ReverseBitsArray2048(byte* input, byte* output)
    {
        ushort[] rev = Rev11Lut;
        for (int i = 0; i < 2048; i++)
        {
            output[rev[i]] = input[i];
        }
    }

    public static bool DecodeGolombRiceLengths(byte* dst, int size, ref OozBitReader2 br)
    {
        byte* p = br.P;
        byte* pEnd = br.PEnd;
        byte* dstEnd = dst + size;
        if (p >= pEnd)
        {
            return false;
        }

        int count = -(int)br.BitPos;
        uint v = (uint)(*p++ & (255 >> (int)br.BitPos));

        for (;;)
        {
            if (v == 0)
            {
                count += 8;
            }
            else
            {
                uint x = RiceCodeBits2Value[v];
                *(uint*)&dst[0] = unchecked((uint)count + (x & 0x0f0f0f0fu));
                *(uint*)&dst[4] = (x >> 4) & 0x0f0f0f0fu;
                dst += RiceCodeBits2Len[v];
                if (dst >= dstEnd)
                {
                    break;
                }
                count = (int)(x >> 28);
            }

            if (p >= pEnd)
            {
                return false;
            }
            v = *p++;
        }

        if (dst > dstEnd)
        {
            int n = (int)(dst - dstEnd);
            do
            {
                v &= v - 1;
            }
            while (--n != 0);
        }

        uint bitpos = 0;
        if ((v & 1) == 0)
        {
            p--;
            uint q = Bsf(v);
            bitpos = 8 - q;
        }

        br.P = p;
        br.BitPos = bitpos;
        return true;
    }

    public static bool DecodeGolombRiceBits(byte* dst, uint size, uint bitcount, ref OozBitReader2 br)
    {
        if (bitcount == 0)
        {
            return true;
        }

        byte* dstEnd = dst + size;
        byte* p = br.P;
        int bitpos = (int)br.BitPos;

        uint bitsRequired = (uint)bitpos + bitcount * size;
        uint bytesRequired = (bitsRequired + 7) >> 3;
        if (bytesRequired > (ulong)(br.PEnd - p))
        {
            return false;
        }

        br.P = p + (bitsRequired >> 3);
        br.BitPos = bitsRequired & 7;

        ulong bak = *(ulong*)dstEnd;

        if (bitcount < 2)
        {
            do
            {
                ulong bits = (byte)(BinaryPrimitives.ReverseEndianness(*(uint*)p) >> (24 - bitpos));
                p += 1;
                bits = (bits | (bits << 28)) & 0xF0000000Ful;
                bits = (bits | (bits << 14)) & 0x3000300030003ul;
                bits = (bits | (bits << 7)) & 0x0101010101010101ul;
                *(ulong*)dst = *(ulong*)dst * 2 + BinaryPrimitives.ReverseEndianness(bits);
                dst += 8;
            }
            while (dst < dstEnd);
        }
        else if (bitcount == 2)
        {
            do
            {
                ulong bits = (ushort)(BinaryPrimitives.ReverseEndianness(*(uint*)p) >> (16 - bitpos));
                p += 2;
                bits = (bits | (bits << 24)) & 0xFF000000FFul;
                bits = (bits | (bits << 12)) & 0xF000F000F000Ful;
                bits = (bits | (bits << 6)) & 0x0303030303030303ul;
                *(ulong*)dst = *(ulong*)dst * 4 + BinaryPrimitives.ReverseEndianness(bits);
                dst += 8;
            }
            while (dst < dstEnd);
        }
        else
        {
            do
            {
                ulong bits = (BinaryPrimitives.ReverseEndianness(*(uint*)p) >> (8 - bitpos)) & 0xffffffu;
                p += 3;
                bits = (bits | (bits << 20)) & 0xFFF00000FFFul;
                bits = (bits | (bits << 10)) & 0x3F003F003F003Ful;
                bits = (bits | (bits << 5)) & 0x0707070707070707ul;
                *(ulong*)dst = *(ulong*)dst * 8 + BinaryPrimitives.ReverseEndianness(bits);
                dst += 8;
            }
            while (dst < dstEnd);
        }

        *(ulong*)dstEnd = bak;
        return true;
    }
}
