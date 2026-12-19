using System.Text;
using Poe2CnPatcher.Core.Text;

namespace Poe2CnPatcher.Core.Dat;

public sealed class DatMergeContext(
    IReadOnlyDictionary<string, byte[]>? intlTables,
    IReadOnlyDictionary<string, byte[]>? cnTables)
{
    private readonly IReadOnlyDictionary<string, byte[]>? _intlTables = intlTables;
    private readonly IReadOnlyDictionary<string, byte[]>? _cnTables = cnTables;
    private readonly Dictionary<string, string[]?> _intlRefKeyCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string[]?> _cnRefKeyCache = new(StringComparer.OrdinalIgnoreCase);

    public string[]? GetReferencePrimaryKeys(string referencedTableName, DatSchemaRegistry? schemaRegistry, bool isCn)
    {
        if (string.IsNullOrWhiteSpace(referencedTableName))
        {
            return null;
        }

        Dictionary<string, string[]?> cache = isCn ? _cnRefKeyCache : _intlRefKeyCache;
        if (cache.TryGetValue(referencedTableName, out string[]? cached))
        {
            return cached;
        }

        IReadOnlyDictionary<string, byte[]>? tableSource = isCn ? _cnTables : _intlTables;
        string[]? keys = null;

        if (tableSource != null && tableSource.TryGetValue(referencedTableName, out byte[]? rawBytes))
        {
            try
            {
                DatFile refDat = DatFile.Parse(rawBytes);
                if (refDat.RowCount > 0)
                {
                    List<DetectedStringColumn> cols = ColumnDiscovery.AnalyzeStandaloneTable(referencedTableName, refDat, schemaRegistry);
                    DetectedStringColumn? pkCol = cols
                        .Where(c => !c.IsArray && c.IsPrimaryKeyCandidate && c.UniqueNonEmptyCount > 0)
                        .OrderByDescending(c => c.Name.Equals("Id", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                        .ThenByDescending(c => c.UniqueNonEmptyCount)
                        .FirstOrDefault();

                    if (pkCol != null && pkCol.UniqueNonEmptyCount * 10 >= refDat.RowCount * 8)
                    {
                        keys = new string[refDat.RowCount];
                        for (int r = 0; r < refDat.RowCount; r++)
                        {
                            keys[r] = refDat.TryReadStringSafe(r, pkCol.Offset, out string val) ? val : string.Empty;
                        }
                    }
                }
            }
            catch
            {
                keys = null;
            }
        }

        cache[referencedTableName] = keys;
        return keys;
    }
}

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
        => MergeTable(tableName, intlEnglishBytes, intlTargetBytes, cnSourceBytes, schemaRegistry, fallbackLocalizer, mergeContext: null);

    public static (byte[] PatchedBytes, DatMergeStats Stats) MergeTable(
        string tableName,
        byte[] intlEnglishBytes,
        byte[] intlTargetBytes,
        byte[]? cnSourceBytes,
        DatSchemaRegistry? schemaRegistry,
        TextLocalizer fallbackLocalizer,
        DatMergeContext? mergeContext)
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
                intlToCnRowMap = BuildRowMapping(tableName, enDat, tcDat, analysis, cnDat, cnCols, schemaRegistry, mergeContext);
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
        string tableName,
        DatFile enDat,
        DatFile tcDat,
        TableColumnAnalysis intlAnalysis,
        DatFile cnDat,
        List<DetectedStringColumn> cnCols,
        DatSchemaRegistry? schemaRegistry,
        DatMergeContext? mergeContext)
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

        if (schemaRegistry != null
            && schemaRegistry.TryGetTable(tableName, out ResolvedTableSchema? tableSchema)
            && tableSchema != null
            && tableSchema.RowWidth == tcDat.RowWidth
            && tableSchema.RowWidth == cnDat.RowWidth)
        {
            Dictionary<int, int>? intPkMap = TryBuildUniqueScalarIntegerKeyRowMapping(tcDat, cnDat, tableSchema);
            if (intPkMap != null && intPkMap.Count > 0)
            {
                return intPkMap;
            }

            if (mergeContext != null)
            {
                Dictionary<int, int>? fkMap = TryBuildUniqueForeignKeyRowMapping(tcDat, cnDat, tableSchema, schemaRegistry, mergeContext);
                if (fkMap != null && fkMap.Count > 0)
                {
                    return fkMap;
                }
            }

            Dictionary<int, int>? compositeMap = TryBuildCompositeStableKeyRowMapping(tcDat, intlAnalysis, cnDat, tableSchema, schemaRegistry, mergeContext);
            if (compositeMap != null && compositeMap.Count > 0)
            {
                if (cnDat.RowCount != tcDat.RowCount || compositeMap.Count * 10 >= tcDat.RowCount * 8)
                {
                    return compositeMap;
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

    private static Dictionary<int, int>? TryBuildUniqueScalarIntegerKeyRowMapping(
        DatFile tcDat,
        DatFile cnDat,
        ResolvedTableSchema tableSchema)
    {
        List<ResolvedColumn> candidates = tableSchema.Columns
            .Where(c => !c.IsArray
                        && !c.IsInterval
                        && !c.IsLocalized
                        && c.Type is "i32" or "u32" or "i64" or "u64" or "i16" or "u16"
                        && (c.IsUnique || c.Name.Equals("Id", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(c => c.Name.Equals("Id", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenByDescending(c => c.IsUnique ? 1 : 0)
            .ThenBy(c => c.Offset)
            .ToList();

        foreach (ResolvedColumn col in candidates)
        {
            Dictionary<long, int> intlCounts = new(tcDat.RowCount);
            long[] intlVals = new long[tcDat.RowCount];
            for (int r = 0; r < tcDat.RowCount; r++)
            {
                long v = ReadScalarIntegerValue(tcDat, r, col);
                intlVals[r] = v;
                intlCounts[v] = intlCounts.TryGetValue(v, out int c) ? c + 1 : 1;
            }

            if (intlCounts.Count * 10 < tcDat.RowCount * 9)
            {
                continue;
            }

            Dictionary<long, int> cnCounts = new(cnDat.RowCount);
            Dictionary<long, int> cnValToRow = new(cnDat.RowCount);
            for (int r = 0; r < cnDat.RowCount; r++)
            {
                long v = ReadScalarIntegerValue(cnDat, r, col);
                cnCounts[v] = cnCounts.TryGetValue(v, out int c) ? c + 1 : 1;
                cnValToRow[v] = r;
            }

            Dictionary<int, int> map = new(tcDat.RowCount);
            for (int r = 0; r < tcDat.RowCount; r++)
            {
                long v = intlVals[r];
                if (intlCounts[v] == 1 && cnCounts.TryGetValue(v, out int cnCnt) && cnCnt == 1)
                {
                    map[r] = cnValToRow[v];
                }
            }

            int minRequired = Math.Max(1, Math.Min(10, Math.Min(tcDat.RowCount, cnDat.RowCount) / 4));
            if (map.Count >= minRequired)
            {
                return map;
            }
        }

        return null;
    }

    private static long ReadScalarIntegerValue(DatFile dat, int row, ResolvedColumn col)
        => col.Type switch
        {
            "bool" or "u8" => dat.ReadByteAt(row, col.Offset),
            "i8" => (sbyte)dat.ReadByteAt(row, col.Offset),
            "u16" => dat.ReadUInt16At(row, col.Offset),
            "i16" => (short)dat.ReadUInt16At(row, col.Offset),
            "u32" => dat.ReadUInt32At(row, col.Offset),
            "i32" or "enumrow" => dat.ReadInt32At(row, col.Offset),
            "i64" or "u64" => unchecked((long)dat.ReadUInt64At(row, col.Offset)),
            _ => 0
        };

    private static Dictionary<int, int>? TryBuildUniqueForeignKeyRowMapping(
        DatFile tcDat,
        DatFile cnDat,
        ResolvedTableSchema tableSchema,
        DatSchemaRegistry schemaRegistry,
        DatMergeContext mergeContext)
    {
        List<ResolvedColumn> fkCandidates = tableSchema.Columns
            .Where(c => !c.IsArray && c.Type == "foreignrow" && !string.IsNullOrEmpty(c.ReferencedTable))
            .OrderByDescending(c => c.IsUnique ? 1 : 0)
            .ThenBy(c => c.Offset)
            .ToList();

        foreach (ResolvedColumn fkCol in fkCandidates)
        {
            string[]? intlRefKeys = mergeContext.GetReferencePrimaryKeys(fkCol.ReferencedTable!, schemaRegistry, isCn: false);
            string[]? cnRefKeys = mergeContext.GetReferencePrimaryKeys(fkCol.ReferencedTable!, schemaRegistry, isCn: true);
            if (intlRefKeys == null || cnRefKeys == null)
            {
                continue;
            }

            Dictionary<string, int> intlKeyCounts = new(tcDat.RowCount, StringComparer.Ordinal);
            string?[] intlRowKeys = new string?[tcDat.RowCount];
            int intlValid = 0;

            for (int r = 0; r < tcDat.RowCount; r++)
            {
                string? key = ResolveForeignKeyId(tcDat, r, fkCol.Offset, intlRefKeys);
                if (key == null) continue;
                intlRowKeys[r] = key;
                intlValid++;
                intlKeyCounts[key] = intlKeyCounts.TryGetValue(key, out int c) ? c + 1 : 1;
            }

            if (intlValid == 0) continue;
            if (!fkCol.IsUnique && intlKeyCounts.Count * 10 < intlValid * 9)
            {
                continue;
            }

            Dictionary<string, int> cnKeyToRow = new(cnDat.RowCount, StringComparer.Ordinal);
            Dictionary<string, int> cnKeyCounts = new(cnDat.RowCount, StringComparer.Ordinal);
            for (int r = 0; r < cnDat.RowCount; r++)
            {
                string? key = ResolveForeignKeyId(cnDat, r, fkCol.Offset, cnRefKeys);
                if (key == null) continue;
                cnKeyCounts[key] = cnKeyCounts.TryGetValue(key, out int c) ? c + 1 : 1;
                cnKeyToRow[key] = r;
            }

            Dictionary<int, int> map = new(tcDat.RowCount);
            for (int r = 0; r < tcDat.RowCount; r++)
            {
                string? key = intlRowKeys[r];
                if (key == null) continue;
                if (intlKeyCounts[key] == 1 && cnKeyCounts.TryGetValue(key, out int cnCnt) && cnCnt == 1)
                {
                    map[r] = cnKeyToRow[key];
                }
            }

            int minRequired = Math.Max(1, Math.Min(10, Math.Min(tcDat.RowCount, cnDat.RowCount) / 4));
            if (map.Count >= minRequired)
            {
                return map;
            }
        }

        return null;
    }

    private static Dictionary<int, int>? TryBuildCompositeStableKeyRowMapping(
        DatFile tcDat,
        TableColumnAnalysis intlAnalysis,
        DatFile cnDat,
        ResolvedTableSchema tableSchema,
        DatSchemaRegistry schemaRegistry,
        DatMergeContext? mergeContext)
    {
        List<(int Offset, string[] IntlRefKeys, string[] CnRefKeys)> fkParts = [];
        List<(int Offset, string[] IntlRefKeys, string[] CnRefKeys)> fkArrayParts = [];

        if (mergeContext != null)
        {
            foreach (ResolvedColumn col in tableSchema.Columns)
            {
                if (col.Type != "foreignrow" || string.IsNullOrEmpty(col.ReferencedTable)) continue;
                string[]? intlRef = mergeContext.GetReferencePrimaryKeys(col.ReferencedTable, schemaRegistry, isCn: false);
                string[]? cnRef = mergeContext.GetReferencePrimaryKeys(col.ReferencedTable, schemaRegistry, isCn: true);
                if (intlRef == null || cnRef == null) continue;

                if (col.IsArray)
                {
                    fkArrayParts.Add((col.Offset, intlRef, cnRef));
                }
                else
                {
                    fkParts.Add((col.Offset, intlRef, cnRef));
                }
            }
        }

        List<int> stableStringOffsets = intlAnalysis.AllStringColumns
            .Where(c => !c.IsArray && !c.IsLocalized && c.DiffRowCount == 0 && c.NonEmptyRowCount > 0)
            .OrderByDescending(c => c.UniqueNonEmptyCount)
            .ThenBy(c => c.Offset)
            .Take(6)
            .Select(c => c.Offset)
            .ToList();

        List<ResolvedColumn> scalarParts = tableSchema.Columns
            .Where(c => !c.IsArray
                        && !c.IsInterval
                        && !c.IsLocalized
                        && c.Type is "i32" or "u32" or "i16" or "u16" or "i8" or "u8" or "bool" or "enumrow")
            .Take(12)
            .ToList();

        if (fkParts.Count == 0 && fkArrayParts.Count == 0 && stableStringOffsets.Count == 0)
        {
            return null;
        }

        string? BuildSignature(DatFile dat, int row, bool isCn)
        {
            StringBuilder sb = new(128);
            bool anyPrimarySignal = false;

            foreach (var fk in fkParts)
            {
                string? val = ResolveForeignKeyId(dat, row, fk.Offset, isCn ? fk.CnRefKeys : fk.IntlRefKeys);
                if (!string.IsNullOrEmpty(val)) anyPrimarySignal = true;
                sb.Append(val ?? string.Empty);
                sb.Append('\u001F');
            }

            foreach (var fka in fkArrayParts)
            {
                string[] refKeys = isCn ? fka.CnRefKeys : fka.IntlRefKeys;
                if (dat.TryReadForeignRowArraySafe(row, fka.Offset, out ulong[] indices) && indices.Length > 0)
                {
                    for (int i = 0; i < indices.Length; i++)
                    {
                        if (i > 0) sb.Append(',');
                        ulong idx = indices[i];
                        if (idx < (ulong)refKeys.Length && refKeys[(int)idx].Length > 0)
                        {
                            sb.Append(refKeys[(int)idx]);
                            anyPrimarySignal = true;
                        }
                    }
                }
                sb.Append('\u001F');
            }

            foreach (int off in stableStringOffsets)
            {
                string val = dat.TryReadStringSafe(row, off, out string s) ? s : string.Empty;
                if (val.Length > 0) anyPrimarySignal = true;
                sb.Append(val);
                sb.Append('\u001F');
            }

            foreach (ResolvedColumn sc in scalarParts)
            {
                sb.Append(ReadScalarIntegerValue(dat, row, sc));
                sb.Append('\u001F');
            }

            return anyPrimarySignal ? sb.ToString() : null;
        }

        Dictionary<string, List<int>> intlGroups = new(tcDat.RowCount, StringComparer.Ordinal);
        for (int r = 0; r < tcDat.RowCount; r++)
        {
            string? sig = BuildSignature(tcDat, r, isCn: false);
            if (sig == null) continue;
            if (!intlGroups.TryGetValue(sig, out List<int>? list))
            {
                list = [];
                intlGroups[sig] = list;
            }
            list.Add(r);
        }

        Dictionary<string, List<int>> cnGroups = new(cnDat.RowCount, StringComparer.Ordinal);
        for (int r = 0; r < cnDat.RowCount; r++)
        {
            string? sig = BuildSignature(cnDat, r, isCn: true);
            if (sig == null) continue;
            if (!cnGroups.TryGetValue(sig, out List<int>? list))
            {
                list = [];
                cnGroups[sig] = list;
            }
            list.Add(r);
        }

        Dictionary<int, int> map = new(tcDat.RowCount);
        foreach ((string sig, List<int> intlRows) in intlGroups)
        {
            if (!cnGroups.TryGetValue(sig, out List<int>? cnRows)) continue;
            if (intlRows.Count == cnRows.Count && intlRows.Count <= 8)
            {
                for (int i = 0; i < intlRows.Count; i++)
                {
                    map[intlRows[i]] = cnRows[i];
                }
            }
        }

        int minRequired = Math.Max(1, Math.Min(10, Math.Min(tcDat.RowCount, cnDat.RowCount) / 10));
        return map.Count >= minRequired ? map : null;
    }

    private static string? ResolveForeignKeyId(DatFile dat, int row, int offset, string[] refKeys)
    {
        ulong fkRow = dat.ReadUInt64At(row, offset);
        if (fkRow >= (ulong)refKeys.Length)
        {
            return null;
        }

        string key = refKeys[(int)fkRow];
        return key.Length > 0 ? key : null;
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
