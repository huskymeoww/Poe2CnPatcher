using System.Buffers.Binary;
using System.Text;

namespace Poe2CnPatcher.Core.Dat;

public sealed class DatFile
{
    public static ReadOnlySpan<byte> MagicSeparator => [0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB];

    public int RowCount { get; }

    public int RowWidth { get; }

    public byte[] FixedData { get; }

    public byte[] VarData { get; }

    private DatFile(int rowCount, int rowWidth, byte[] fixedData, byte[] varData)
    {
        RowCount = rowCount;
        RowWidth = rowWidth;
        FixedData = fixedData;
        VarData = varData;
    }

    public static DatFile Parse(ReadOnlySpan<byte> rawBytes)
    {
        if (rawBytes.Length < 12)
        {
            throw new InvalidDataException($"无效的 .datc64 文件：长度仅 {rawBytes.Length} 字节。");
        }

        int rowCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(rawBytes[..4]));
        int sepOffset = FindSeparatorOffset(rawBytes, rowCount);
        if (sepOffset < 4)
        {
            throw new InvalidDataException("未在 .datc64 文件中找到有效的 0xBB*8 分隔符。");
        }

        int fixedSize = sepOffset - 4;
        int rowWidth = rowCount > 0 ? fixedSize / rowCount : 0;
        if (rowCount > 0 && fixedSize % rowCount != 0)
        {
            throw new InvalidDataException(
                $".datc64 固定区长度 ({fixedSize}) 不能被行数 ({rowCount}) 整除。");
        }

        byte[] fixedData = rawBytes.Slice(4, fixedSize).ToArray();
        byte[] varData = rawBytes[sepOffset..].ToArray();
        return new DatFile(rowCount, rowWidth, fixedData, varData);
    }

    private static int FindSeparatorOffset(ReadOnlySpan<byte> rawBytes, int rowCount)
    {
        if (rowCount == 0)
        {
            return rawBytes.Slice(4, 8).SequenceEqual(MagicSeparator) ? 4 : rawBytes.IndexOf(MagicSeparator);
        }

        int searchStart = 4;
        int fallback = -1;
        while (searchStart <= rawBytes.Length - 8)
        {
            int rel = rawBytes[searchStart..].IndexOf(MagicSeparator);
            if (rel < 0)
            {
                break;
            }

            int pos = searchStart + rel;
            if (fallback < 0)
            {
                fallback = pos;
            }

            if ((pos - 4) % rowCount == 0)
            {
                return pos;
            }

            searchStart = pos + 1;
        }

        return fallback;
    }

    public ulong ReadUInt64At(int rowIndex, int colOffset)
    {
        int pos = rowIndex * RowWidth + colOffset;
        return BinaryPrimitives.ReadUInt64LittleEndian(FixedData.AsSpan(pos, 8));
    }

    public uint ReadUInt32At(int rowIndex, int colOffset)
    {
        int pos = rowIndex * RowWidth + colOffset;
        return BinaryPrimitives.ReadUInt32LittleEndian(FixedData.AsSpan(pos, 4));
    }

    public ushort ReadUInt16At(int rowIndex, int colOffset)
    {
        int pos = rowIndex * RowWidth + colOffset;
        return BinaryPrimitives.ReadUInt16LittleEndian(FixedData.AsSpan(pos, 2));
    }

    public int ReadInt32At(int rowIndex, int colOffset)
    {
        int pos = rowIndex * RowWidth + colOffset;
        return BinaryPrimitives.ReadInt32LittleEndian(FixedData.AsSpan(pos, 4));
    }

    public byte ReadByteAt(int rowIndex, int colOffset)
    {
        int pos = rowIndex * RowWidth + colOffset;
        return FixedData[pos];
    }

    public bool TryReadForeignRowArraySafe(int rowIndex, int colOffset, out ulong[] targetRows)
    {
        targetRows = [];
        if (colOffset < 0 || colOffset + 16 > RowWidth)
        {
            return false;
        }

        int pos = rowIndex * RowWidth + colOffset;
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(FixedData.AsSpan(pos, 8));
        ulong arrayOffset = BinaryPrimitives.ReadUInt64LittleEndian(FixedData.AsSpan(pos + 8, 8));

        if (count == 0)
        {
            return true;
        }

        if (count > 4096 || arrayOffset > (ulong)VarData.Length || count * 16 > (ulong)VarData.Length - arrayOffset)
        {
            return false;
        }

        ulong[] result = new ulong[(int)count];
        int basePos = (int)arrayOffset;
        for (int i = 0; i < (int)count; i++)
        {
            result[i] = BinaryPrimitives.ReadUInt64LittleEndian(VarData.AsSpan(basePos + i * 16, 8));
        }

        targetRows = result;
        return true;
    }

    public string ReadString(int rowIndex, int colOffset)
    {
        ulong varOffset = ReadUInt64At(rowIndex, colOffset);
        return ReadUtf16StringAtVarOffset(varOffset);
    }

    public string[] ReadStringArray(int rowIndex, int colOffset)
    {
        int pos = rowIndex * RowWidth + colOffset;
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(FixedData.AsSpan(pos, 8));
        ulong arrayOffset = BinaryPrimitives.ReadUInt64LittleEndian(FixedData.AsSpan(pos + 8, 8));

        if (count == 0)
        {
            return [];
        }

        if (count > 100_000 || arrayOffset > (ulong)VarData.Length || count * 8 > (ulong)VarData.Length - arrayOffset)
        {
            throw new InvalidDataException(
                $"读取 string[] 越界: row={rowIndex}, colOffset={colOffset}, count={count}, arrayOffset={arrayOffset}, varLen={VarData.Length}");
        }

        string[] result = new string[(int)count];
        int basePos = (int)arrayOffset;
        for (int i = 0; i < (int)count; i++)
        {
            ulong strOffset = BinaryPrimitives.ReadUInt64LittleEndian(VarData.AsSpan(basePos + i * 8, 8));
            result[i] = ReadUtf16StringAtVarOffset(strOffset);
        }

        return result;
    }

    public bool TryReadStringSafe(int rowIndex, int colOffset, out string value)
    {
        value = string.Empty;
        if (colOffset < 0 || colOffset + 8 > RowWidth)
        {
            return false;
        }

        ulong varOffset = ReadUInt64At(rowIndex, colOffset);
        return TryReadUtf16StringAtVarOffset(varOffset, out value);
    }

    public string ReadUtf16StringAtVarOffset(ulong varOffset)
    {
        if (!TryReadUtf16StringAtVarOffset(varOffset, out string value))
        {
            throw new InvalidDataException(
                $"VarData 字符串偏移越界或缺少终止符: varOffset={varOffset}, varLen={VarData.Length}");
        }

        return value;
    }

    public bool TryReadUtf16StringAtVarOffset(ulong varOffset, out string value)
    {
        value = string.Empty;
        if (varOffset < 8 || VarData.Length < 12 || varOffset > (ulong)(VarData.Length - 4))
        {
            return false;
        }

        int start = (int)varOffset;
        int pos = start;
        while (pos + 4 <= VarData.Length)
        {
            if (VarData[pos] == 0 && VarData[pos + 1] == 0 && VarData[pos + 2] == 0 && VarData[pos + 3] == 0)
            {
                value = pos == start
                    ? string.Empty
                    : Encoding.Unicode.GetString(VarData, start, pos - start);
                return true;
            }
            pos += 2;
        }

        return false;
    }

    public byte[] ToBytes()
    {
        byte[] output = new byte[4 + FixedData.Length + VarData.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0, 4), (uint)RowCount);
        FixedData.CopyTo(output, 4);
        VarData.CopyTo(output, 4 + FixedData.Length);
        return output;
    }

    public DatFileBuilder CreatePatchBuilder() => new(this);
}

public sealed class DatFileBuilder
{
    private readonly int _rowCount;
    private readonly int _rowWidth;
    private readonly byte[] _fixedData;
    private readonly MemoryStream _varDataStream;
    private readonly Dictionary<string, ulong> _stringPool = new(StringComparer.Ordinal);

    internal DatFileBuilder(DatFile source)
    {
        _rowCount = source.RowCount;
        _rowWidth = source.RowWidth;
        _fixedData = (byte[])source.FixedData.Clone();
        _varDataStream = new MemoryStream(source.VarData.Length + 4096);
        _varDataStream.Write(source.VarData, 0, source.VarData.Length);

        if ((_varDataStream.Length & 1) != 0)
        {
            _varDataStream.WriteByte(0);
        }
    }

    public ulong AppendString(string text)
    {
        if (_stringPool.TryGetValue(text, out ulong existingOffset))
        {
            return existingOffset;
        }

        ulong offset = (ulong)_varDataStream.Position;
        if (text.Length > 0)
        {
            byte[] encoded = Encoding.Unicode.GetBytes(text);
            _varDataStream.Write(encoded, 0, encoded.Length);
        }

        _varDataStream.Write([0, 0, 0, 0], 0, 4);
        _stringPool[text] = offset;
        return offset;
    }

    public void SetString(int rowIndex, int colOffset, string newValue)
    {
        ulong newOffset = AppendString(newValue);
        int pos = rowIndex * _rowWidth + colOffset;
        BinaryPrimitives.WriteUInt64LittleEndian(_fixedData.AsSpan(pos, 8), newOffset);
    }

    public void SetStringArray(int rowIndex, int colOffset, IReadOnlyList<string> newValues)
    {
        int pos = rowIndex * _rowWidth + colOffset;
        if (newValues.Count == 0)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(_fixedData.AsSpan(pos, 8), 0);
            BinaryPrimitives.WriteUInt64LittleEndian(_fixedData.AsSpan(pos + 8, 8), 8);
            return;
        }

        ulong[] offsets = new ulong[newValues.Count];
        for (int i = 0; i < newValues.Count; i++)
        {
            offsets[i] = AppendString(newValues[i]);
        }

        while ((_varDataStream.Position & 7) != 0)
        {
            _varDataStream.WriteByte(0);
        }

        ulong arrayOffset = (ulong)_varDataStream.Position;
        Span<byte> buf = stackalloc byte[8];
        for (int i = 0; i < offsets.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buf, offsets[i]);
            _varDataStream.Write(buf);
        }

        BinaryPrimitives.WriteUInt64LittleEndian(_fixedData.AsSpan(pos, 8), (ulong)newValues.Count);
        BinaryPrimitives.WriteUInt64LittleEndian(_fixedData.AsSpan(pos + 8, 8), arrayOffset);
    }

    public byte[] BuildBytes()
    {
        byte[] varBytes = _varDataStream.ToArray();
        byte[] output = new byte[4 + _fixedData.Length + varBytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0, 4), (uint)_rowCount);
        _fixedData.CopyTo(output, 4);
        varBytes.CopyTo(output, 4 + _fixedData.Length);
        return output;
    }
}
