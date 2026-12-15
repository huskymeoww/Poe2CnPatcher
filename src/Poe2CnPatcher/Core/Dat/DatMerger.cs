using Poe2CnPatcher.Core.Text;

namespace Poe2CnPatcher.Core.Dat;

public sealed record DatMergeStats(
    string TableName,
    bool UsedExactSchema,
    bool UsedCnSource,
    int RowCount,
    int LocalizedColumnCount,
    int CellsFromCnSource,
    int CellsFromFallback,
    int CellsUnchanged,
    bool Modified);

public static class DatMerger
{
    public static (byte[] PatchedBytes, DatMergeStats Stats) MergeTable(
        string tableName,
        byte[] intlEnglishBytes,
        byte[] intlTargetBytes,
        byte[]? cnSourceBytes,
        DatSchemaRegistry? schemaRegistry,
        TextLocalizer fallbackLocalizer)
    {
        DatFile tcDat = DatFile.Parse(intlTargetBytes);
        if (tcDat.RowCount == 0)
        {
            return (intlTargetBytes, new DatMergeStats(tableName, true, false, 0, 0, 0, 0, 0, false));
        }

        DatFile enDat = DatFile.Parse(intlEnglishBytes);
        TableColumnAnalysis analysis = ColumnDiscovery.AnalyzeInternationalTable(tableName, enDat, tcDat, schemaRegistry);

        if (analysis.LocalizedColumns.Count == 0)
        {
            return (intlTargetBytes, new DatMergeStats(
                tableName, analysis.UsedExactSchema, false, tcDat.RowCount, 0, 0, 0, 0, false));
        }

        DatFile? cnDat = null;
        Dictionary<int, int>? intlToCnRowMap = null;
        Dictionary<int, DetectedStringColumn>? intlColOffsetToCnCol = null;

        if (cnSourceBytes != null)
        {
            cnDat = DatFile.Parse(cnSourceBytes);
            if (cnDat.RowCount > 0)
            {
                List<DetectedStringColumn> cnCols = ColumnDiscovery.AnalyzeStandaloneTable(tableName, cnDat, schemaRegistry);
                intlToCnRowMap = BuildRowMapping(enDat, tcDat, analysis, cnDat, cnCols);
                if (intlToCnRowMap.Count > 0)
                {
                    intlColOffsetToCnCol = BuildColumnMapping(analysis, cnDat, cnCols, intlToCnRowMap);
                }
            }
        }

        bool usedCn = cnDat != null && intlToCnRowMap != null && intlColOffsetToCnCol != null && intlColOffsetToCnCol.Count > 0;

        DatFileBuilder builder = tcDat.CreatePatchBuilder();
        int fromCn = 0;
        int fromFallback = 0;
        int unchanged = 0;

        for (int r = 0; r < tcDat.RowCount; r++)
        {
            bool hasCnRow = usedCn && intlToCnRowMap!.TryGetValue(r, out int mappedCnRow);
            int cnRow = hasCnRow ? intlToCnRowMap![r] : -1;

            foreach (DetectedStringColumn col in analysis.LocalizedColumns)
            {
                DetectedStringColumn? cnCol = null;
                if (hasCnRow)
                {
                    intlColOffsetToCnCol!.TryGetValue(col.Offset, out cnCol);
                }

                if (col.IsArray)
                {
                    string[] origArr = tcDat.ReadStringArray(r, col.Offset);
                    if (origArr.Length == 0)
                    {
                        unchanged++;
                        continue;
                    }

                    string[]? newArr = null;
                    bool arrFromCn = false;
                    if (cnCol != null && cnCol.IsArray)
                    {
                        string[] cnArr = cnDat!.ReadStringArray(cnRow, cnCol.Offset);
                        if (cnArr.Length == origArr.Length && cnArr.Any(s => s.Length > 0))
                        {
                            string[] mergedArr = new string[origArr.Length];
                            bool usedAnyCnElement = false;
                            for (int i = 0; i < origArr.Length; i++)
                            {
                                string cnElem = cnArr[i];
                                if (!string.IsNullOrEmpty(cnElem) && !ShouldRejectCnOverride(tableName, origArr[i], cnElem))
                                {
                                    mergedArr[i] = cnElem;
                                    usedAnyCnElement = true;
                                }
                                else
                                {
                                    mergedArr[i] = fallbackLocalizer.ConvertGameText(origArr[i]);
                                }
                            }

                            if (usedAnyCnElement)
                            {
                                newArr = mergedArr;
                                arrFromCn = true;
                                fromCn++;
                            }
                        }
                    }

                    if (newArr == null)
                    {
                        newArr = new string[origArr.Length];
                        bool anyChanged = false;
                        for (int i = 0; i < origArr.Length; i++)
                        {
                            newArr[i] = fallbackLocalizer.ConvertGameText(origArr[i]);
                            if (!string.Equals(newArr[i], origArr[i], StringComparison.Ordinal))
                            {
                                anyChanged = true;
                            }
                        }

                        if (anyChanged)
                        {
                            fromFallback++;
                        }
                        else
                        {
                            unchanged++;
                            continue;
                        }
                    }

                    if (!newArr.SequenceEqual(origArr, StringComparer.Ordinal))
                    {
                        builder.SetStringArray(r, col.Offset, newArr);
                    }
                    else if (!arrFromCn)
                    {
                        unchanged++;
                    }
                }
                else
                {
                    string origVal = tcDat.ReadString(r, col.Offset);
                    if (origVal.Length == 0)
                    {
                        unchanged++;
                        continue;
                    }

                    string? newVal = null;
                    bool takenFromCn = false;

                    if (cnCol != null && !cnCol.IsArray)
                    {
                        string cnVal = cnDat!.ReadString(cnRow, cnCol.Offset);
                        if (!string.IsNullOrEmpty(cnVal) && !ShouldRejectCnOverride(tableName, origVal, cnVal))
                        {
                            newVal = cnVal;
                            takenFromCn = true;
                        }
                    }

                    if (newVal == null)
                    {
                        newVal = fallbackLocalizer.ConvertGameText(origVal);
                    }

                    if (!string.Equals(newVal, origVal, StringComparison.Ordinal))
                    {
                        builder.SetString(r, col.Offset, newVal);
                        if (takenFromCn) fromCn++;
                        else fromFallback++;
                    }
                    else
                    {
                        if (takenFromCn) fromCn++;
                        else unchanged++;
                    }
                }
            }
        }

        bool modified = fromCn > 0 || fromFallback > 0;
        byte[] resultBytes = modified ? builder.BuildBytes() : intlTargetBytes;

        if (modified)
        {
            DatFile verify = DatFile.Parse(resultBytes);
            if (verify.RowCount != tcDat.RowCount || verify.RowWidth != tcDat.RowWidth)
            {
                throw new InvalidOperationException(
                    $"表 {tableName} 重建后自检失败: 期望 ({tcDat.RowCount}x{tcDat.RowWidth})，实际 ({verify.RowCount}x{verify.RowWidth})");
            }
        }

        return (resultBytes, new DatMergeStats(
            tableName,
            analysis.UsedExactSchema,
            usedCn,
            tcDat.RowCount,
            analysis.LocalizedColumns.Count,
            fromCn,
            fromFallback,
            unchanged,
            modified));
    }

    private static Dictionary<int, int> BuildRowMapping(
        DatFile enDat,
        DatFile tcDat,
        TableColumnAnalysis intlAnalysis,
        DatFile cnDat,
        List<DetectedStringColumn> cnCols)
    {
        Dictionary<int, int> map = new(tcDat.RowCount);

        if (intlAnalysis.PrimaryKeyColumn != null)
        {
            DetectedStringColumn intlPk = intlAnalysis.PrimaryKeyColumn;
            HashSet<string> intlPkSet = new(StringComparer.Ordinal);
            string[] intlPkValues = new string[tcDat.RowCount];

            for (int r = 0; r < tcDat.RowCount; r++)
            {
                string key = tcDat.ReadString(r, intlPk.Offset);
                intlPkValues[r] = key;
                if (key.Length > 0) intlPkSet.Add(key);
            }

            DetectedStringColumn? bestCnPk = null;
            int bestOverlap = 0;

            foreach (DetectedStringColumn cnCol in cnCols.Where(c => !c.IsArray))
            {
                int overlap = 0;
                int probeLimit = Math.Min(cnDat.RowCount, 500);
                for (int r = 0; r < probeLimit; r++)
                {
                    if (cnDat.TryReadStringSafe(r, cnCol.Offset, out string val) && val.Length > 0 && intlPkSet.Contains(val))
                    {
                        overlap++;
                    }
                }

                if (overlap > bestOverlap)
                {
                    bestOverlap = overlap;
                    bestCnPk = cnCol;
                }
            }

            int minRequired = Math.Max(1, Math.Min(5, (int)(Math.Min(cnDat.RowCount, 500) * 0.30)));
            if (bestCnPk != null && bestOverlap >= minRequired)
            {
                Dictionary<string, int> cnKeyToRow = new(cnDat.RowCount, StringComparer.Ordinal);
                for (int r = 0; r < cnDat.RowCount; r++)
                {
                    if (cnDat.TryReadStringSafe(r, bestCnPk.Offset, out string val) && val.Length > 0)
                    {
                        cnKeyToRow.TryAdd(val, r);
                    }
                }

                for (int r = 0; r < tcDat.RowCount; r++)
                {
                    string key = intlPkValues[r];
                    if (key.Length > 0 && cnKeyToRow.TryGetValue(key, out int cnRow))
                    {
                        map[r] = cnRow;
                    }
                }

                if (map.Count > 0)
                {
                    return map;
                }
            }
        }

        if (cnDat.RowCount == tcDat.RowCount)
        {
            for (int r = 0; r < tcDat.RowCount; r++)
            {
                map[r] = r;
            }
        }

        return map;
    }

    private static Dictionary<int, DetectedStringColumn> BuildColumnMapping(
        TableColumnAnalysis intlAnalysis,
        DatFile cnDat,
        List<DetectedStringColumn> cnCols,
        Dictionary<int, int> rowMap)
    {
        Dictionary<int, DetectedStringColumn> colMap = new();
        HashSet<int> usedCnOffsets = [];

        foreach (DetectedStringColumn intlCol in intlAnalysis.LocalizedColumns)
        {
            if (intlCol.Name.StartsWith("auto_", StringComparison.Ordinal)) continue;

            DetectedStringColumn? matched = cnCols.FirstOrDefault(c =>
                !usedCnOffsets.Contains(c.Offset)
                && c.IsArray == intlCol.IsArray
                && c.Name.Equals(intlCol.Name, StringComparison.OrdinalIgnoreCase));
            if (matched != null)
            {
                colMap[intlCol.Offset] = matched;
                usedCnOffsets.Add(matched.Offset);
            }
        }

        if (cnDat.RowWidth == intlAnalysis.RowWidth)
        {
            foreach (DetectedStringColumn intlCol in intlAnalysis.LocalizedColumns)
            {
                if (colMap.ContainsKey(intlCol.Offset)) continue;

                DetectedStringColumn? matched = cnCols.FirstOrDefault(c =>
                    !usedCnOffsets.Contains(c.Offset)
                    && c.IsArray == intlCol.IsArray
                    && c.Offset == intlCol.Offset);
                if (matched != null)
                {
                    colMap[intlCol.Offset] = matched;
                    usedCnOffsets.Add(matched.Offset);
                }
            }
        }

        List<DetectedStringColumn> remainingIntlScalar = intlAnalysis.LocalizedColumns
            .Where(c => !colMap.ContainsKey(c.Offset) && !c.IsArray)
            .OrderBy(c => c.Offset)
            .ToList();
        List<DetectedStringColumn> remainingCnScalar = cnCols
            .Where(c => !usedCnOffsets.Contains(c.Offset) && c.IsLocalized && !c.IsArray)
            .OrderBy(c => c.Offset)
            .ToList();

        if (remainingIntlScalar.Count > 0 && remainingIntlScalar.Count == remainingCnScalar.Count)
        {
            for (int i = 0; i < remainingIntlScalar.Count; i++)
            {
                colMap[remainingIntlScalar[i].Offset] = remainingCnScalar[i];
                usedCnOffsets.Add(remainingCnScalar[i].Offset);
            }
        }

        List<DetectedStringColumn> remainingIntlArray = intlAnalysis.LocalizedColumns
            .Where(c => !colMap.ContainsKey(c.Offset) && c.IsArray)
            .OrderBy(c => c.Offset)
            .ToList();
        List<DetectedStringColumn> remainingCnArray = cnCols
            .Where(c => !usedCnOffsets.Contains(c.Offset) && c.IsLocalized && c.IsArray)
            .OrderBy(c => c.Offset)
            .ToList();

        if (remainingIntlArray.Count > 0 && remainingIntlArray.Count == remainingCnArray.Count)
        {
            for (int i = 0; i < remainingIntlArray.Count; i++)
            {
                colMap[remainingIntlArray[i].Offset] = remainingCnArray[i];
                usedCnOffsets.Add(remainingCnArray[i].Offset);
            }
        }

        return colMap;
    }

    internal static bool ShouldRejectCnOverride(string tableName, string intlTcVal, string cnVal)
    {
        if (string.IsNullOrEmpty(cnVal) || string.IsNullOrEmpty(intlTcVal))
        {
            return false;
        }

        if (tableName.Equals("commands", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!ContainsCjk(intlTcVal))
        {
            return false;
        }

        if (IsDevPlaceholder(cnVal) && !IsDevPlaceholder(intlTcVal))
        {
            return true;
        }

        if (!ContainsCjk(cnVal) && ContainsAsciiLetter(cnVal))
        {
            if (IsShortUpperAcronym(cnVal))
            {
                return false;
            }
            return true;
        }

        return false;
    }

    private static bool IsDevPlaceholder(string value)
    {
        if (value.Contains("[DNT", StringComparison.OrdinalIgnoreCase)
            || value.Contains("[UNUSED", StringComparison.OrdinalIgnoreCase)
            || value.Contains("Placeholder", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string trimmed = value.Trim();
        return trimmed.Equals("WIP", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("TEMP", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("TBD", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("TODO", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("N/A", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("NAME", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("RENAME ME", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("DESCRIBE ME", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsShortUpperAcronym(string value)
    {
        ReadOnlySpan<char> trimmed = value.AsSpan().Trim();
        if (trimmed.Length == 0 || trimmed.Length > 3)
        {
            return false;
        }

        bool hasLetter = false;
        foreach (char c in trimmed)
        {
            if (c is >= 'A' and <= 'Z')
            {
                hasLetter = true;
            }
            else if (c is < '0' or > '9')
            {
                return false;
            }
        }
        return hasLetter;
    }

    private static bool ContainsCjk(string value)
    {
        foreach (char c in value)
        {
            if ((c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3400 && c <= 0x4DBF))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ContainsAsciiLetter(string value)
    {
        foreach (char c in value)
        {
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))
            {
                return true;
            }
        }
        return false;
    }
}
