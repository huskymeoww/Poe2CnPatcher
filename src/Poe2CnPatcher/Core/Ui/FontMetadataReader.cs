using System.Buffers.Binary;
using System.Text;

namespace Poe2CnPatcher.Core.Ui;

public sealed record FontMetadata(
    string FamilyName,
    string? LocalizedFamilyName,
    string Format,
    int FileSizeBytes,
    int CollectionFontCount,
    bool IsVariableFont,
    int SampleCjkHitCount,
    int SampleCjkTotalCount)
{

    public bool HasSimplifiedChineseGlyphs =>
        SampleCjkTotalCount > 0 && SampleCjkHitCount * 5 >= SampleCjkTotalCount * 4;

    public bool ExceedsGdiFaceNameLimit => FamilyName.Length > 31;
}

public static class FontMetadataReader
{

    public const int MaxCustomFontBytes = 120 * 1024 * 1024;

    public static readonly string[] SupportedExtensions = [".ttf", ".otf", ".ttc"];

    private const string SampleSimplifiedChars = "的一是在不了有和人这中大为上个国时伤剑护";

    private const uint TagTrueType = 0x00010000;
    private const uint TagTrueApple = 0x74727565;
    private const uint TagTyp1 = 0x74797031;
    private const uint TagOtto = 0x4F54544F;
    private const uint TagTtcf = 0x74746366;
    private const uint TagName = 0x6E616D65;
    private const uint TagCmap = 0x636D6170;
    private const uint TagFvar = 0x66766172;

    public static bool HasSupportedExtension(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string ext = Path.GetExtension(path);
        return SupportedExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
    }

    public static FontMetadata ReadFromFile(string fontPath)
    {
        if (string.IsNullOrWhiteSpace(fontPath) || !File.Exists(fontPath))
        {
            throw new FileNotFoundException($"未找到字体文件: {fontPath}", fontPath);
        }

        FileInfo info = new(fontPath);
        if (info.Length <= 0)
        {
            throw new InvalidDataException($"字体文件为空: {fontPath}");
        }

        if (info.Length > MaxCustomFontBytes)
        {
            throw new InvalidDataException(
                $"字体文件过大 ({info.Length / 1024.0 / 1024.0:F1} MB)，超过允许上限 ({MaxCustomFontBytes / 1024 / 1024} MB)。");
        }

        byte[] data = File.ReadAllBytes(fontPath);
        return ReadFromBytes(data);
    }

    public static FontMetadata ReadFromBytes(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12)
        {
            throw new InvalidDataException("文件过小，不是有效的 TTF / OTF / TTC 字体文件。");
        }

        if (data.Length > MaxCustomFontBytes)
        {
            throw new InvalidDataException(
                $"字体数据过大 ({data.Length / 1024.0 / 1024.0:F1} MB)，超过允许上限 ({MaxCustomFontBytes / 1024 / 1024} MB)。");
        }

        uint magic = BinaryPrimitives.ReadUInt32BigEndian(data);
        int fontOffset = 0;
        int collectionCount = 1;
        string format;

        if (magic == TagTtcf)
        {

            if (data.Length < 16)
            {
                throw new InvalidDataException("TTC 字体集合头部不完整。");
            }

            uint numFonts = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
            if (numFonts == 0 || numFonts > 1024)
            {
                throw new InvalidDataException($"TTC 字体集合包含无效的子字体数量: {numFonts}");
            }

            long offsetTableEnd = 12L + numFonts * 4L;
            if (offsetTableEnd > data.Length)
            {
                throw new InvalidDataException("TTC 字体集合偏移表越界。");
            }

            uint firstOffset = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(12, 4));
            if (firstOffset >= (uint)data.Length || (long)firstOffset + 12 > data.Length)
            {
                throw new InvalidDataException("TTC 首个子字体偏移越界。");
            }

            fontOffset = (int)firstOffset;
            collectionCount = (int)numFonts;
            uint subMagic = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(fontOffset, 4));
            if (!IsValidSfntMagic(subMagic))
            {
                throw new InvalidDataException("TTC 首个子字体不是有效的 TrueType / OpenType 结构。");
            }

            format = "TrueType Collection (.ttc)";
        }
        else if (IsValidSfntMagic(magic))
        {
            format = magic == TagOtto ? "OpenType CFF (.otf)" : "TrueType (.ttf)";
        }
        else
        {
            throw new InvalidDataException("不是有效的 TTF / OTF / TTC 字体文件（文件头魔数不匹配）。");
        }

        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(fontOffset + 4, 2));
        if (numTables == 0)
        {
            throw new InvalidDataException("字体表目录为空。");
        }

        long tableDirStart = (long)fontOffset + 12;
        long tableDirEnd = tableDirStart + numTables * 16L;
        if (tableDirEnd > data.Length)
        {
            throw new InvalidDataException("字体表目录越界，文件可能已损坏。");
        }

        (int Offset, int Length)? nameTable = null;
        (int Offset, int Length)? cmapTable = null;
        bool hasFvar = false;

        for (int i = 0; i < numTables; i++)
        {
            int entryPos = (int)(tableDirStart + i * 16L);
            uint tag = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(entryPos, 4));
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(entryPos + 8, 4));
            uint length = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(entryPos + 12, 4));

            if (tag == TagFvar)
            {
                hasFvar = true;
                continue;
            }

            if (tag is not (TagName or TagCmap))
            {
                continue;
            }

            if ((long)offset + length > data.Length || length > int.MaxValue || offset > int.MaxValue)
            {
                continue;
            }

            if (tag == TagName)
            {
                nameTable = ((int)offset, (int)length);
            }
            else if (tag == TagCmap)
            {
                cmapTable = ((int)offset, (int)length);
            }
        }

        if (nameTable == null)
        {
            throw new InvalidDataException("字体缺少必需的 name 表，无法提取字体家族名。");
        }

        (string familyName, string? localizedZhName) = ParseNameTable(
            data.Slice(nameTable.Value.Offset, nameTable.Value.Length));

        if (string.IsNullOrWhiteSpace(familyName))
        {
            throw new InvalidDataException("未能从字体的 name 表中解析出有效的字体家族名。");
        }

        int cjkHits = cmapTable.HasValue
            ? CountCjkCoverage(data.Slice(cmapTable.Value.Offset, cmapTable.Value.Length))
            : 0;

        return new FontMetadata(
            FamilyName: familyName,
            LocalizedFamilyName: localizedZhName,
            Format: format,
            FileSizeBytes: data.Length,
            CollectionFontCount: collectionCount,
            IsVariableFont: hasFvar,
            SampleCjkHitCount: cjkHits,
            SampleCjkTotalCount: SampleSimplifiedChars.Length);
    }

    private static bool IsValidSfntMagic(uint magic)
        => magic is TagTrueType or TagTrueApple or TagTyp1 or TagOtto;

    private static (string FamilyName, string? LocalizedZhName) ParseNameTable(ReadOnlySpan<byte> table)
    {
        if (table.Length < 6)
        {
            throw new InvalidDataException("字体 name 表头不完整。");
        }

        ushort count = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(2, 2));
        ushort stringOffset = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(4, 2));
        if (stringOffset > table.Length)
        {
            throw new InvalidDataException("字体 name 表字符串偏移越界。");
        }

        List<(ushort NameId, ushort PlatformId, ushort EncodingId, ushort LanguageId, string Value)> records = [];
        for (int i = 0; i < count; i++)
        {
            int recPos = 6 + i * 12;
            if (recPos + 12 > table.Length)
            {
                break;
            }

            ushort platformId = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(recPos, 2));
            ushort encodingId = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(recPos + 2, 2));
            ushort languageId = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(recPos + 4, 2));
            ushort nameId = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(recPos + 6, 2));
            ushort length = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(recPos + 8, 2));
            ushort offset = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(recPos + 10, 2));

            if (nameId is not (1 or 4 or 16) || length == 0)
            {
                continue;
            }

            int strStart = stringOffset + offset;
            if (strStart < 0 || strStart + length > table.Length)
            {
                continue;
            }

            string? decoded = DecodeNameString(platformId, encodingId, table.Slice(strStart, length));
            if (string.IsNullOrWhiteSpace(decoded))
            {
                continue;
            }

            records.Add((nameId, platformId, encodingId, languageId, decoded));
        }

        string? bestFamily = records
            .OrderByDescending(r => ScoreRecord(r.NameId, r.PlatformId, r.EncodingId, r.LanguageId, r.Value))
            .Select(r => r.Value)
            .FirstOrDefault();

        string? zhLocalized = records
            .Where(r => r.PlatformId == 3 && r.LanguageId == 0x0804 && r.NameId is 1 or 16)
            .OrderBy(r => r.NameId == 1 ? 0 : 1)
            .Select(r => r.Value)
            .FirstOrDefault();

        return (bestFamily ?? string.Empty, zhLocalized);
    }

    private static int ScoreRecord(ushort nameId, ushort platformId, ushort encodingId, ushort languageId, string value)
    {
        int score = nameId switch
        {
            1 => 10_000,
            16 => 5_000,
            4 => 1_000,
            _ => 0
        };

        if (platformId == 3)
        {
            score += encodingId is 1 or 10 ? 2_000 : 1_000;
            score += languageId switch
            {
                0x0409 => 600,
                0x0804 => 500,
                0x0404 => 350,
                _ => 200
            };
        }
        else if (platformId == 0)
        {
            score += 900;
        }
        else if (platformId == 1 && encodingId == 0)
        {
            score += 600;
        }

        if (value.Length <= 31)
        {
            score += 50;
        }

        if (value.Contains(','))
        {
            score -= 500;
        }

        return score;
    }

    private static string? DecodeNameString(ushort platformId, ushort encodingId, ReadOnlySpan<byte> bytes)
    {
        string raw;
        if (platformId == 3 || platformId == 0)
        {
            if ((bytes.Length & 1) != 0)
            {
                return null;
            }
            raw = Encoding.BigEndianUnicode.GetString(bytes);
        }
        else if (platformId == 1 && encodingId == 0)
        {
            raw = Encoding.Latin1.GetString(bytes);
        }
        else
        {
            return null;
        }

        string cleaned = raw.Replace("\0", string.Empty).Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    private static int CountCjkCoverage(ReadOnlySpan<byte> cmap)
    {
        if (cmap.Length < 4)
        {
            return 0;
        }

        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(2, 2));
        int bestPriority = -1;
        int bestOffset = -1;
        ushort bestFormat = 0;

        for (int i = 0; i < numTables; i++)
        {
            int recPos = 4 + i * 8;
            if (recPos + 8 > cmap.Length)
            {
                break;
            }

            ushort platformId = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(recPos, 2));
            ushort encodingId = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(recPos + 2, 2));
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(cmap.Slice(recPos + 4, 4));
            if (offset + 4 > (uint)cmap.Length)
            {
                continue;
            }

            ushort format = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice((int)offset, 2));
            int priority = (platformId, encodingId, format) switch
            {
                (3, 10, 12) => 100,
                (0, 4, 12) => 95,
                (3, 1, 4) => 90,
                (0, 3, 4) => 85,
                (_, _, 12) => 70,
                (_, _, 4) => 60,
                _ => -1
            };

            if (priority > bestPriority)
            {
                bestPriority = priority;
                bestOffset = (int)offset;
                bestFormat = format;
            }
        }

        if (bestOffset < 0)
        {
            return 0;
        }

        ReadOnlySpan<byte> sub = cmap[bestOffset..];
        int hits = 0;
        foreach (char ch in SampleSimplifiedChars)
        {
            bool mapped = bestFormat == 12
                ? HasGlyphFormat12(sub, ch)
                : HasGlyphFormat4(sub, ch);
            if (mapped)
            {
                hits++;
            }
        }

        return hits;
    }

    private static bool HasGlyphFormat12(ReadOnlySpan<byte> sub, uint codePoint)
    {
        if (sub.Length < 16)
        {
            return false;
        }

        uint numGroups = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(12, 4));
        long maxGroups = (sub.Length - 16L) / 12L;
        int groupCount = (int)Math.Min(numGroups, maxGroups);

        int lo = 0;
        int hi = groupCount - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int pos = 16 + mid * 12;
            uint start = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(pos, 4));
            uint end = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(pos + 4, 4));

            if (codePoint < start)
            {
                hi = mid - 1;
            }
            else if (codePoint > end)
            {
                lo = mid + 1;
            }
            else
            {
                uint startGlyph = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(pos + 8, 4));
                return startGlyph + (codePoint - start) != 0;
            }
        }

        return false;
    }

    private static bool HasGlyphFormat4(ReadOnlySpan<byte> sub, ushort codePoint)
    {
        if (sub.Length < 16)
        {
            return false;
        }

        ushort segCountX2 = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6, 2));
        if ((segCountX2 & 1) != 0 || segCountX2 == 0)
        {
            return false;
        }

        int segCount = segCountX2 / 2;
        int endCodesStart = 14;
        int startCodesStart = endCodesStart + segCountX2 + 2;
        int idDeltaStart = startCodesStart + segCountX2;
        int idRangeOffsetStart = idDeltaStart + segCountX2;

        if (idRangeOffsetStart + segCountX2 > sub.Length)
        {
            return false;
        }

        int lo = 0;
        int hi = segCount - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            ushort endCode = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(endCodesStart + mid * 2, 2));
            if (codePoint > endCode)
            {
                lo = mid + 1;
            }
            else
            {
                ushort startCode = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(startCodesStart + mid * 2, 2));
                if (codePoint < startCode)
                {
                    hi = mid - 1;
                }
                else
                {
                    short idDelta = BinaryPrimitives.ReadInt16BigEndian(sub.Slice(idDeltaStart + mid * 2, 2));
                    int rangeEntryPos = idRangeOffsetStart + mid * 2;
                    ushort idRangeOffset = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(rangeEntryPos, 2));

                    if (idRangeOffset == 0)
                    {
                        return ((codePoint + idDelta) & 0xFFFF) != 0;
                    }

                    int glyphPos = rangeEntryPos + idRangeOffset + (codePoint - startCode) * 2;
                    if (glyphPos < 0 || glyphPos + 2 > sub.Length)
                    {
                        return false;
                    }

                    ushort rawGlyph = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(glyphPos, 2));
                    if (rawGlyph == 0)
                    {
                        return false;
                    }

                    return ((rawGlyph + idDelta) & 0xFFFF) != 0;
                }
            }
        }

        return false;
    }
}
