using System.Buffers.Binary;

namespace Poe2CnPatcher.Core.Dat;

public sealed record DetectedStringColumn(
    int Offset,
    bool IsArray,
    string Name,
    bool IsLocalized,
    bool IsPrimaryKeyCandidate,
    int DiffRowCount,
    int NonEmptyRowCount,
    int UniqueNonEmptyCount,
    string SampleEnglish,
    string SampleTarget);

public sealed record TableColumnAnalysis(
    string TableName,
    bool UsedExactSchema,
    int RowCount,
    int RowWidth,
    IReadOnlyList<DetectedStringColumn> AllStringColumns,
    IReadOnlyList<DetectedStringColumn> LocalizedColumns,
    DetectedStringColumn? PrimaryKeyColumn);

public static class ColumnDiscovery
{
    public static TableColumnAnalysis AnalyzeInternationalTable(
        string tableName,
        DatFile englishDat,
        DatFile targetDat,
        DatSchemaRegistry? schemaRegistry)
    {
        if (targetDat.RowCount == 0)
        {
            return new TableColumnAnalysis(tableName, true, 0, targetDat.RowWidth, [], [], null);
        }

        bool sameLayout = englishDat.RowCount == targetDat.RowCount && englishDat.RowWidth == targetDat.RowWidth;
        ResolvedTableSchema? schema = null;
        schemaRegistry?.TryGetTable(tableName, out schema);

        if (schema != null && schema.RowWidth == targetDat.RowWidth)
        {
            return AnalyzeWithExactSchema(tableName, englishDat, targetDat, schema, sameLayout);
        }

        return AnalyzeByBilingualDiscovery(tableName, englishDat, targetDat, schema, sameLayout);
    }

    public static List<DetectedStringColumn> AnalyzeStandaloneTable(
        string tableName,
        DatFile dat,
        DatSchemaRegistry? schemaRegistry)
    {
        if (dat.RowCount == 0)
        {
            return [];
        }

        ResolvedTableSchema? schema = null;
        schemaRegistry?.TryGetTable(tableName, out schema);

        if (schema != null && schema.RowWidth == dat.RowWidth)
        {
            List<DetectedStringColumn> cols = [];
            foreach (ResolvedColumn col in schema.Columns)
            {
                if (col.Type != "string") continue;
                var stats = InspectSingleTableColumn(dat, col.Offset, col.IsArray, strictHeuristic: false);
                if (!stats.Valid) continue;
                bool isPk = !col.IsArray && !col.IsLocalized &&
                            (col.IsUnique || col.Name.Equals("Id", StringComparison.OrdinalIgnoreCase));
                cols.Add(new DetectedStringColumn(
                    col.Offset, col.IsArray, col.Name,
                    IsLocalized: !col.IsFilePath && !isPk,
                    IsPrimaryKeyCandidate: isPk,
                    DiffRowCount: 0,
                    stats.NonEmptyCount, stats.UniqueCount,
                    stats.Sample, stats.Sample));
            }
            return cols;
        }

        return ScanStandaloneColumns(dat, schema);
    }

    private static TableColumnAnalysis AnalyzeWithExactSchema(
        string tableName,
        DatFile englishDat,
        DatFile targetDat,
        ResolvedTableSchema schema,
        bool sameLayout)
    {
        List<DetectedStringColumn> allCols = [];

        foreach (ResolvedColumn col in schema.Columns)
        {
            if (col.Type != "string")
            {
                continue;
            }

            var stats = InspectPairColumn(englishDat, targetDat, col.Offset, col.IsArray, sameLayout, strictHeuristic: false);
            if (!stats.Valid)
            {
                continue;
            }

            bool isIdName = col.Name.Equals("Id", StringComparison.OrdinalIgnoreCase)
                         || col.Name.Equals("Key", StringComparison.OrdinalIgnoreCase);

            bool isPk = !col.IsArray && !col.IsLocalized && stats.DiffCount == 0
                     && (col.IsUnique || isIdName)
                     && stats.UniqueCount > 0;

            bool isLocalized = !col.IsFilePath && !isPk && !isIdName
                            && (stats.DiffCount > 0 || (col.IsLocalized && stats.HasCommonCjkInTarget));

            allCols.Add(new DetectedStringColumn(
                col.Offset,
                col.IsArray,
                col.Name,
                isLocalized,
                isPk,
                stats.DiffCount,
                stats.NonEmptyCount,
                stats.UniqueCount,
                stats.SampleEn,
                stats.SampleTarget));
        }

        DetectedStringColumn? pk = SelectBestPrimaryKey(allCols, targetDat.RowCount);
        List<DetectedStringColumn> localized = allCols.Where(c => c.IsLocalized).ToList();
        return new TableColumnAnalysis(tableName, true, targetDat.RowCount, targetDat.RowWidth, allCols, localized, pk);
    }

    private static TableColumnAnalysis AnalyzeByBilingualDiscovery(
        string tableName,
        DatFile englishDat,
        DatFile targetDat,
        ResolvedTableSchema? fallbackSchema,
        bool sameLayout)
    {
        Dictionary<(int Offset, bool IsArray), ResolvedColumn> schemaHints = new();
        if (fallbackSchema != null)
        {
            foreach (ResolvedColumn col in fallbackSchema.Columns)
            {
                if (col.Type == "string" && col.Offset + col.ByteSize <= targetDat.RowWidth)
                {
                    schemaHints[(col.Offset, col.IsArray)] = col;
                }
            }
        }

        List<(int Offset, bool IsArray, PairColumnStats Stats, ResolvedColumn? Hint)> candidates = [];

        for (int off = 0; off <= targetDat.RowWidth - 16; off++)
        {
            schemaHints.TryGetValue((off, true), out ResolvedColumn? hint);
            PairColumnStats stats = InspectPairColumn(englishDat, targetDat, off, isArray: true, sameLayout, strictHeuristic: true, hasSchemaHint: hint != null);
            if (stats.Valid && stats.NonEmptyCount > 0)
            {
                candidates.Add((off, true, stats, hint));
            }
        }

        for (int off = 0; off <= targetDat.RowWidth - 8; off++)
        {
            schemaHints.TryGetValue((off, false), out ResolvedColumn? hint);
            PairColumnStats stats = InspectPairColumn(englishDat, targetDat, off, isArray: false, sameLayout, strictHeuristic: true, hasSchemaHint: hint != null);
            if (stats.Valid && (stats.NonEmptyCount > 0 || stats.DiffCount > 0))
            {
                candidates.Add((off, false, stats, hint));
            }
        }

        List<int> matchedHintOffsets = candidates
            .Where(c => c.Hint != null)
            .Select(c => c.Offset)
            .Distinct()
            .OrderBy(x => x)
            .ToList();

        if (matchedHintOffsets.Count >= 2 && fallbackSchema != null)
        {
            int firstAnchor = matchedHintOffsets[0];
            int lastAnchor = matchedHintOffsets[^1];
            candidates.RemoveAll(c =>
                c.Hint == null
                && c.Offset > firstAnchor
                && c.Offset < lastAnchor
                && !schemaHints.ContainsKey((c.Offset, c.IsArray)));
        }

        List<(int Offset, bool IsArray, PairColumnStats Stats, ResolvedColumn? Hint)> selected = ResolveOverlaps(candidates);

        List<DetectedStringColumn> allCols = [];
        int autoIdx = 0;
        foreach (var (off, isArray, stats, hint) in selected.OrderBy(c => c.Offset))
        {
            string colName = hint != null ? $"{hint.Name}" : $"auto_{autoIdx++}_at_{off}";
            bool isFilePath = (hint?.IsFilePath ?? false)
                           || LooksLikeNonIdAssetFile(stats.SampleEn)
                           || LooksLikeNonIdAssetFile(stats.SampleTarget);
            bool isMetadataId = LooksLikeMetadataId(stats.SampleEn) && stats.DiffCount == 0;
            bool isIdHint = hint != null && (hint.Name.Equals("Id", StringComparison.OrdinalIgnoreCase)
                                          || hint.Name.Equals("Key", StringComparison.OrdinalIgnoreCase));

            bool isLocalized = !isFilePath && !isMetadataId && !isIdHint
                            && stats.DiffCount > 0
                            && stats.TargetNonEmptyCount > 0
                            && stats.HasCommonCjkInTarget;

            bool isPk = !isArray && !isLocalized && stats.DiffCount == 0
                     && (isIdHint
                         || (hint?.IsUnique == true && stats.UniqueCount > 0)
                         || (stats.UniqueCount >= Math.Max(1, (int)(targetDat.RowCount * 0.90))
                             && (IsLikelyIdentifier(stats.SampleEn) || isMetadataId)));

            allCols.Add(new DetectedStringColumn(
                off,
                isArray,
                colName,
                isLocalized,
                isPk,
                stats.DiffCount,
                stats.NonEmptyCount,
                stats.UniqueCount,
                stats.SampleEn,
                stats.SampleTarget));
        }

        DetectedStringColumn? pk = SelectBestPrimaryKey(allCols, targetDat.RowCount);
        List<DetectedStringColumn> localized = allCols.Where(c => c.IsLocalized).ToList();
        return new TableColumnAnalysis(tableName, false, targetDat.RowCount, targetDat.RowWidth, allCols, localized, pk);
    }

    private static List<DetectedStringColumn> ScanStandaloneColumns(DatFile dat, ResolvedTableSchema? fallbackSchema)
    {
        Dictionary<(int Offset, bool IsArray), ResolvedColumn> schemaHints = new();
        if (fallbackSchema != null)
        {
            foreach (ResolvedColumn col in fallbackSchema.Columns)
            {
                if (col.Type == "string" && col.Offset + col.ByteSize <= dat.RowWidth)
                {
                    schemaHints[(col.Offset, col.IsArray)] = col;
                }
            }
        }

        List<(int Offset, bool IsArray, SingleColumnStats Stats, ResolvedColumn? Hint)> candidates = [];

        for (int off = 0; off <= dat.RowWidth - 16; off++)
        {
            schemaHints.TryGetValue((off, true), out ResolvedColumn? hint);
            var stats = InspectSingleTableColumn(dat, off, isArray: true, strictHeuristic: true, hasSchemaHint: hint != null);
            if (stats.Valid && stats.NonEmptyCount > 0)
            {
                candidates.Add((off, true, stats, hint));
            }
        }

        for (int off = 0; off <= dat.RowWidth - 8; off++)
        {
            schemaHints.TryGetValue((off, false), out ResolvedColumn? hint);
            var stats = InspectSingleTableColumn(dat, off, isArray: false, strictHeuristic: true, hasSchemaHint: hint != null);
            if (stats.Valid && stats.NonEmptyCount > 0)
            {
                candidates.Add((off, false, stats, hint));
            }
        }

        List<(int Offset, bool IsArray, SingleColumnStats Stats, ResolvedColumn? Hint)> chosen = [];
        bool[] used = new bool[dat.RowWidth];

        foreach (var cand in candidates
            .OrderByDescending(c => c.Hint != null ? 1 : 0)
            .ThenByDescending(c => c.IsArray ? 1 : 0)
            .ThenByDescending(c => c.Stats.HasCommonCjk ? 1 : 0)
            .ThenByDescending(c => c.Stats.NonEmptyCount)
            .ThenBy(c => c.Offset))
        {
            int width = cand.IsArray ? 16 : 8;
            bool overlaps = false;
            for (int b = cand.Offset; b < cand.Offset + width; b++)
            {
                if (used[b]) { overlaps = true; break; }
            }
            if (overlaps) continue;
            for (int b = cand.Offset; b < cand.Offset + width; b++) used[b] = true;
            chosen.Add(cand);
        }

        List<DetectedStringColumn> result = [];
        int idx = 0;
        foreach (var (off, isArray, stats, hint) in chosen.OrderBy(c => c.Offset))
        {
            bool isFilePath = (hint?.IsFilePath ?? false) || LooksLikeNonIdAssetFile(stats.Sample);
            bool isMetadataId = LooksLikeMetadataId(stats.Sample);
            bool isPk = !isArray && !stats.HasCommonCjk
                     && ((hint != null && (hint.IsUnique || hint.Name.Equals("Id", StringComparison.OrdinalIgnoreCase)))
                         || (stats.UniqueCount >= Math.Max(1, (int)(dat.RowCount * 0.90))
                             && (IsLikelyIdentifier(stats.Sample) || isMetadataId)));
            result.Add(new DetectedStringColumn(
                off, isArray, hint?.Name ?? $"cn_auto_{idx++}_at_{off}",
                IsLocalized: !isFilePath && !isPk && !isMetadataId && stats.HasCommonCjk,
                IsPrimaryKeyCandidate: isPk,
                DiffRowCount: 0,
                stats.NonEmptyCount, stats.UniqueCount,
                stats.Sample, stats.Sample));
        }

        return result;
    }

    private static List<(int Offset, bool IsArray, PairColumnStats Stats, ResolvedColumn? Hint)> ResolveOverlaps(
        List<(int Offset, bool IsArray, PairColumnStats Stats, ResolvedColumn? Hint)> candidates)
    {
        if (candidates.Count == 0) return [];

        int maxEnd = candidates.Max(c => c.Offset + (c.IsArray ? 16 : 8));
        bool[] used = new bool[maxEnd];
        List<(int Offset, bool IsArray, PairColumnStats Stats, ResolvedColumn? Hint)> selected = [];

        var ordered = candidates
            .OrderByDescending(c => c.Stats.DiffCount > 0 && c.Stats.HasCommonCjkInTarget ? 1 : 0)
            .ThenByDescending(c => c.Hint != null ? 1 : 0)
            .ThenByDescending(c => c.Stats.DiffCount > 0 ? 1 : 0)
            .ThenByDescending(c => c.IsArray ? 1 : 0)
            .ThenByDescending(c => c.Stats.NonEmptyCount)
            .ThenBy(c => c.Offset);

        foreach (var cand in ordered)
        {
            int width = cand.IsArray ? 16 : 8;
            bool conflict = false;
            for (int i = cand.Offset; i < cand.Offset + width; i++)
            {
                if (used[i]) { conflict = true; break; }
            }
            if (conflict) continue;

            for (int i = cand.Offset; i < cand.Offset + width; i++) used[i] = true;
            selected.Add(cand);
        }

        return selected;
    }

    private static DetectedStringColumn? SelectBestPrimaryKey(List<DetectedStringColumn> allCols, int rowCount)
    {
        DetectedStringColumn? explicitId = allCols.FirstOrDefault(c =>
            !c.IsArray && !c.IsLocalized && c.Name.Equals("Id", StringComparison.OrdinalIgnoreCase) && c.UniqueNonEmptyCount > 0);
        if (explicitId != null) return explicitId;

        return allCols
            .Where(c => c.IsPrimaryKeyCandidate && !c.IsArray && c.UniqueNonEmptyCount > 0)
            .OrderByDescending(c => c.UniqueNonEmptyCount)
            .ThenBy(c => c.Offset)
            .FirstOrDefault();
    }

    private readonly record struct PairColumnStats(
        bool Valid,
        int DiffCount,
        int TranslatedRowCount,
        int NonEmptyCount,
        int TargetNonEmptyCount,
        int UniqueCount,
        bool HasCommonCjkInTarget,
        string SampleEn,
        string SampleTarget);

    private readonly record struct SingleColumnStats(
        bool Valid,
        int NonEmptyCount,
        int UniqueCount,
        bool HasCommonCjk,
        string Sample);

    private static PairColumnStats InspectPairColumn(
        DatFile enDat,
        DatFile tcDat,
        int offset,
        bool isArray,
        bool sameLayout,
        bool strictHeuristic,
        bool hasSchemaHint = false)
    {
        int rows = tcDat.RowCount;
        int diffCount = 0;
        int translatedRowCount = 0;
        int rawPtrDiffCount = 0;
        int nonEmpty = 0;
        int targetNonEmpty = 0;
        int cleanBoundaryCount = 0;
        int totalCheckedPtrs = 0;
        int rareOnlyCjkCount = 0;
        bool hasCommonCjk = false;
        string sampleEn = string.Empty;
        string sampleTc = string.Empty;
        HashSet<string>? uniqueValues = isArray ? null : new HashSet<string>(StringComparer.Ordinal);

        for (int r = 0; r < rows; r++)
        {
            if (isArray)
            {
                if (!TryReadStringArrayStrict(tcDat, r, offset, strictHeuristic, out string[] tcArr, out int tcClean, out int tcTotal))
                {
                    return default;
                }

                cleanBoundaryCount += tcClean;
                totalCheckedPtrs += tcTotal;

                string[] enArr = [];
                if (sameLayout)
                {
                    if (!TryReadStringArrayStrict(enDat, r, offset, strictHeuristic, out enArr, out _, out _))
                    {
                        return default;
                    }

                    if (tcArr.Length > 0 && enDat.ReadUInt64At(r, offset + 8) != tcDat.ReadUInt64At(r, offset + 8))
                    {
                        rawPtrDiffCount++;
                    }
                }

                if (tcArr.Length > 0 || enArr.Length > 0) nonEmpty++;
                if (tcArr.Length > 0) targetNonEmpty++;

                if (sameLayout && !tcArr.SequenceEqual(enArr, StringComparer.Ordinal))
                {
                    diffCount++;
                    if (tcArr.Any(s => s.Length > 0)) translatedRowCount++;
                }

                foreach (string s in tcArr)
                {
                    if (!hasCommonCjk && ContainsCommonCjk(s)) hasCommonCjk = true;
                    if (string.IsNullOrEmpty(sampleTc) && !string.IsNullOrEmpty(s)) sampleTc = s;
                }
                foreach (string s in enArr)
                {
                    if (string.IsNullOrEmpty(sampleEn) && !string.IsNullOrEmpty(s)) sampleEn = s;
                }
            }
            else
            {
                if (!TryReadStringStrict(tcDat, r, offset, strictHeuristic, out string tcVal, out bool tcClean))
                {
                    return default;
                }

                if (tcVal.Length > 0)
                {
                    totalCheckedPtrs++;
                    if (tcClean) cleanBoundaryCount++;
                    targetNonEmpty++;
                    if (IsRareCjkGarbage(tcVal)) rareOnlyCjkCount++;
                }

                string enVal = string.Empty;
                if (sameLayout)
                {
                    if (!TryReadStringStrict(enDat, r, offset, strictHeuristic, out enVal, out bool enClean))
                    {
                        return default;
                    }

                    if (enVal.Length > 0)
                    {
                        totalCheckedPtrs++;
                        if (enClean) cleanBoundaryCount++;
                    }

                    if (enDat.ReadUInt64At(r, offset) != tcDat.ReadUInt64At(r, offset))
                    {
                        rawPtrDiffCount++;
                    }
                }

                if (tcVal.Length > 0 || enVal.Length > 0)
                {
                    nonEmpty++;
                    uniqueValues!.Add(sameLayout && enVal.Length > 0 ? enVal : tcVal);
                }

                if (sameLayout && !string.Equals(enVal, tcVal, StringComparison.Ordinal))
                {
                    diffCount++;
                    if (tcVal.Length > 0)
                    {
                        translatedRowCount++;
                        if (string.IsNullOrEmpty(sampleTc))
                        {
                            sampleEn = enVal;
                            sampleTc = tcVal;
                        }
                    }
                }

                if (!hasCommonCjk && ContainsCommonCjk(tcVal)) hasCommonCjk = true;
                if (string.IsNullOrEmpty(sampleTc) && tcVal.Length > 0) sampleTc = tcVal;
                if (string.IsNullOrEmpty(sampleEn) && enVal.Length > 0) sampleEn = enVal;
            }
        }

        if (strictHeuristic)
        {
            if (!hasSchemaHint && totalCheckedPtrs > 0 && (double)cleanBoundaryCount / totalCheckedPtrs < 0.90)
            {
                return default;
            }

            if (sameLayout && diffCount >= 2 && enDat.VarData.Length != tcDat.VarData.Length && rawPtrDiffCount == 0)
            {
                return default;
            }

            if (targetNonEmpty > 0 && (double)rareOnlyCjkCount / targetNonEmpty >= 0.50)
            {
                return default;
            }

            if (!hasSchemaHint && sameLayout && diffCount >= 5 && targetNonEmpty == 0)
            {
                return default;
            }
        }

        return new PairColumnStats(
            Valid: true,
            DiffCount: diffCount,
            TranslatedRowCount: translatedRowCount,
            NonEmptyCount: nonEmpty,
            TargetNonEmptyCount: targetNonEmpty,
            UniqueCount: uniqueValues?.Count ?? 0,
            HasCommonCjkInTarget: hasCommonCjk,
            SampleEn: Truncate(sampleEn, 40),
            SampleTarget: Truncate(sampleTc, 40));
    }

    private static SingleColumnStats InspectSingleTableColumn(
        DatFile dat,
        int offset,
        bool isArray,
        bool strictHeuristic,
        bool hasSchemaHint = false)
    {
        int rows = dat.RowCount;
        int nonEmpty = 0;
        bool hasCommonCjk = false;
        int cleanBoundaryCount = 0;
        int totalCheckedPtrs = 0;
        int rareOnlyCjkCount = 0;
        string sample = string.Empty;
        HashSet<string>? unique = isArray ? null : new HashSet<string>(StringComparer.Ordinal);

        for (int r = 0; r < rows; r++)
        {
            if (isArray)
            {
                if (!TryReadStringArrayStrict(dat, r, offset, strictHeuristic, out string[] arr, out int c, out int t))
                {
                    return default;
                }
                cleanBoundaryCount += c;
                totalCheckedPtrs += t;
                if (arr.Length > 0) nonEmpty++;
                foreach (string s in arr)
                {
                    if (!hasCommonCjk && ContainsCommonCjk(s)) hasCommonCjk = true;
                    if (string.IsNullOrEmpty(sample) && s.Length > 0) sample = s;
                }
            }
            else
            {
                if (!TryReadStringStrict(dat, r, offset, strictHeuristic, out string val, out bool clean))
                {
                    return default;
                }
                if (val.Length > 0)
                {
                    totalCheckedPtrs++;
                    if (clean) cleanBoundaryCount++;
                    if (IsRareCjkGarbage(val)) rareOnlyCjkCount++;
                    nonEmpty++;
                    unique!.Add(val);
                    if (!hasCommonCjk && ContainsCommonCjk(val)) hasCommonCjk = true;
                    if (string.IsNullOrEmpty(sample)) sample = val;
                }
            }
        }

        if (strictHeuristic)
        {
            if (!hasSchemaHint && totalCheckedPtrs > 0 && (double)cleanBoundaryCount / totalCheckedPtrs < 0.90)
            {
                return default;
            }
            if (nonEmpty > 0 && (double)rareOnlyCjkCount / nonEmpty >= 0.50)
            {
                return default;
            }
        }

        return new SingleColumnStats(true, nonEmpty, unique?.Count ?? 0, hasCommonCjk, Truncate(sample, 40));
    }

    private static bool TryReadStringStrict(
        DatFile dat,
        int rowIndex,
        int colOffset,
        bool strictHeuristic,
        out string value,
        out bool boundaryClean)
    {
        value = string.Empty;
        boundaryClean = true;
        if (colOffset < 0 || colOffset + 8 > dat.RowWidth)
        {
            return false;
        }

        ulong varOffset = dat.ReadUInt64At(rowIndex, colOffset);
        if (!dat.TryReadUtf16StringAtVarOffset(varOffset, out string s))
        {
            return false;
        }

        if (!IsValidGameText(s, strictHeuristic))
        {
            return false;
        }

        if (strictHeuristic && s.Length > 0)
        {
            boundaryClean = IsCleanStringBoundary(dat.VarData, (int)varOffset);
        }

        value = s;
        return true;
    }

    private static bool TryReadStringArrayStrict(
        DatFile dat,
        int rowIndex,
        int colOffset,
        bool strictHeuristic,
        out string[] values,
        out int cleanCount,
        out int totalCount)
    {
        values = [];
        cleanCount = 0;
        totalCount = 0;
        int pos = rowIndex * dat.RowWidth + colOffset;
        if (pos < 0 || pos + 16 > dat.FixedData.Length)
        {
            return false;
        }

        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(dat.FixedData.AsSpan(pos, 8));
        ulong arrayOffset = BinaryPrimitives.ReadUInt64LittleEndian(dat.FixedData.AsSpan(pos + 8, 8));

        if (count == 0)
        {
            return arrayOffset <= (ulong)dat.VarData.Length;
        }

        if (count > 2048 || arrayOffset < 8 || arrayOffset > (ulong)dat.VarData.Length
            || count * 8 > (ulong)dat.VarData.Length - arrayOffset)
        {
            return false;
        }

        string[] arr = new string[(int)count];
        int basePos = (int)arrayOffset;
        for (int i = 0; i < (int)count; i++)
        {
            ulong strOffset = BinaryPrimitives.ReadUInt64LittleEndian(dat.VarData.AsSpan(basePos + i * 8, 8));
            if (!dat.TryReadUtf16StringAtVarOffset(strOffset, out string s) || !IsValidGameText(s, strictHeuristic))
            {
                return false;
            }
            if (strictHeuristic && s.Length > 0)
            {
                totalCount++;
                if (IsCleanStringBoundary(dat.VarData, (int)strOffset))
                {
                    cleanCount++;
                }
            }
            arr[i] = s;
        }

        values = arr;
        return true;
    }

    private static bool IsCleanStringBoundary(byte[] varData, int offset)
    {
        if (offset == 8) return true;
        if (offset < 10) return false;

        ushort prev1 = BinaryPrimitives.ReadUInt16LittleEndian(varData.AsSpan(offset - 2, 2));
        if (prev1 == 0) return true;

        if (offset >= 12)
        {
            ushort prev2 = BinaryPrimitives.ReadUInt16LittleEndian(varData.AsSpan(offset - 4, 2));
            if (IsLikelyMidTextChar(prev1) && IsLikelyMidTextChar(prev2))
            {
                return false;
            }
        }
        else if (IsLikelyMidTextChar(prev1))
        {
            return false;
        }

        return true;
    }

    private static bool IsLikelyMidTextChar(ushort ch)
        => (ch >= 'a' && ch <= 'z')
        || (ch >= 'A' && ch <= 'Z')
        || (ch >= '0' && ch <= '9')
        || ch is ' ' or '/' or '_' or '-' or '.' or ',' or '!' or '?' or ':' or '|' or ']' or '['
        || (ch >= 0x4E00 && ch <= 0x9FFF)
        || (ch >= 0x3000 && ch <= 0x303F)
        || (ch >= 0xFF01 && ch <= 0xFF5E);

    private static bool IsValidGameText(string s, bool strictHeuristic)
    {
        if (s.Length > 32768) return false;

        int byteSwappedAsciiCount = 0;

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c < 0x20 && c != '\t' && c != '\n' && c != '\r')
            {
                return false;
            }
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false;
                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return false;
            }

            if (strictHeuristic && (c & 0x00FF) == 0 && (c >> 8) >= 0x20 && (c >> 8) <= 0x7E)
            {
                byteSwappedAsciiCount++;
            }
        }

        if (strictHeuristic && s.Length >= 6 && byteSwappedAsciiCount * 5 >= s.Length * 4)
        {
            return false;
        }

        return true;
    }

    private static bool IsRareCjkGarbage(string s)
    {
        if (s.Length is < 1 or > 3) return false;
        bool hasRare = false;
        foreach (char c in s)
        {
            if (c >= 0x4E00 && c <= 0x9FFF) return false;
            if (c >= 0x3400 && c <= 0x4DBF) hasRare = true;
            else if (c < 0x20 || c > 0x7E) hasRare = true;
            else return false;
        }
        return hasRare;
    }

    public static bool ContainsCommonCjk(string s)
    {
        foreach (char c in s)
        {
            if (c >= 0x4E00 && c <= 0x9FFF) return true;
        }
        return false;
    }

    private static bool LooksLikeMetadataId(string s)
        => s.StartsWith("Metadata/", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeNonIdAssetFile(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        return s.StartsWith("Art/", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("Audio/", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("Data/", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith(".dds", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith(".ot", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith(".otc", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith(".bk2", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith(".ao", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLikelyIdentifier(string s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Length > 128) return false;
        foreach (char c in s)
        {
            if (c > 0x7E || char.IsWhiteSpace(c)) return false;
        }
        return true;
    }

    private static string Truncate(string s, int maxLen)
    {
        string flat = s.Replace("\r", "").Replace("\n", "\\n");
        return flat.Length <= maxLen ? flat : flat[..maxLen] + "...";
    }
}
