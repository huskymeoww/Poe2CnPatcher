using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Poe2CnPatcher.Core.Bundles;
using Poe2CnPatcher.Core.Csd;
using Poe2CnPatcher.Core.Dat;
using Poe2CnPatcher.Core.Source;
using Poe2CnPatcher.Core.Text;
using Poe2CnPatcher.Core.Ui;

namespace Poe2CnPatcher.Core.Patch;

public sealed class PatchBuildOptions
{
    public required string TargetGgpkPath { get; init; }

    public required string OutputZipPath { get; init; }

    public string? CnSourcePath { get; init; }

    public string? SchemaJsonPath { get; init; }

    public string? CustomGlossaryPath { get; init; }

    public bool PatchUiFontSettings { get; init; } = true;

    public UiFontOptions FontOptions { get; init; } = UiFontOptions.Default;

    public bool AutoDownloadSchema { get; init; } = true;
}

public sealed class PatchBuildReport
{
    public string BuiltAtUtc { get; set; } = DateTime.UtcNow.ToString("O");
    public string Mode { get; set; } = string.Empty;
    public string? CnSourceDescription { get; set; }
    public string TargetGgpkPath { get; set; } = string.Empty;
    public string OutputZipPath { get; set; } = string.Empty;
    public double ElapsedSeconds { get; set; }
    public int AutoExtractedGlossaryTerms { get; set; }
    public int DatTablesProcessed { get; set; }
    public int DatTablesModified { get; set; }
    public int DatTablesFromCnSource { get; set; }
    public int DatCellsFromCnSource { get; set; }
    public int DatCellsFromFallback { get; set; }
    public int CsdFilesProcessed { get; set; }
    public int CsdBlocksFromExternalCn { get; set; }
    public int CsdBlocksFromBuiltinSc { get; set; }
    public int CsdBlocksFromFallback { get; set; }
    public bool UiFontSettingsPatched { get; set; }
    public string FontSetting { get; set; } = string.Empty;
    public string? CustomFontSlotPath { get; set; }
    public int TotalFilesInPatchZip { get; set; }
    public List<DatMergeStats> TableDetails { get; set; } = [];
}

public static class PatchBuilder
{
    private const string DefaultSchemaUrl = "https://github.com/poe-tool-dev/dat-schema/releases/download/latest/schema.min.json";

    internal static readonly (string Label, string Url, int TimeoutSeconds)[] SchemaDownloadSources =
    [
        ("官方源", DefaultSchemaUrl, 10),
        ("镜像源 gh-proxy.com", "https://gh-proxy.com/" + DefaultSchemaUrl, 10),
        ("镜像源 ghfast.top", "https://ghfast.top/" + DefaultSchemaUrl, 10),
        ("镜像源 hk.gh-proxy.com", "https://hk.gh-proxy.com/" + DefaultSchemaUrl, 10)
    ];

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<PatchBuildReport> BuildAsync(PatchBuildOptions options)
    {
        Stopwatch sw = Stopwatch.StartNew();

        ClientTarget target = ClientTarget.Resolve(options.TargetGgpkPath);

        DatSchemaRegistry? schemaRegistry = await LoadOrFetchSchemaAsync(options.SchemaJsonPath, options.AutoDownloadSchema);

        CnDataSource? cnSource = null;
        if (!string.IsNullOrWhiteSpace(options.CnSourcePath))
        {
            Console.WriteLine($"[国服源] 正在加载外部国服数据源: {options.CnSourcePath}");
            cnSource = CnDataSource.Load(options.CnSourcePath);
            Console.WriteLine($"[国服源] 已加载 ({cnSource.SourceKind}): 数据表 {cnSource.DatTables.Count} 张, 词缀文件 {cnSource.CsdFiles.Count} 个");
        }

        Console.WriteLine($"[提取] 正在以只读模式读取国际服客户端: {target.DisplayPath}");
        Dictionary<string, byte[]> intlEnTables = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, byte[]> intlTcTables = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, byte[]> intlCsdFiles = new(StringComparer.OrdinalIgnoreCase);
        byte[]? intlTcUiXml = null;
        byte[]? intlTencentUiXml = null;
        HashSet<string> existingAssetsLower = new(StringComparer.OrdinalIgnoreCase);

        using (ClientIndexSession session = target.OpenReadOnly())
        {
            int failedPaths = session.Index.ParsePaths();
            Console.WriteLine($"[提取] 索引解析完成 ({session.Description}): 共 {session.Index.Files.Count:N0} 个文件 (未解析路径 {failedPaths})");

            List<ManagedFileRecord> toExtract = [];

            foreach (ManagedFileRecord rec in session.Index.Files.Values)
            {
                if (rec.Path == null) continue;
                string p = rec.Path.ToLowerInvariant();

                if (p.StartsWith("art/2dart/fonts/", StringComparison.Ordinal))
                {
                    existingAssetsLower.Add(p);
                }

                if (p.StartsWith("data/balance/traditional chinese/", StringComparison.Ordinal)
                    && p.EndsWith(".datc64", StringComparison.Ordinal))
                {
                    toExtract.Add(rec);
                    string fileName = Path.GetFileName(p);
                    if (session.Index.TryGetFile($"data/balance/{fileName}", out ManagedFileRecord? enRec) && enRec != null)
                    {
                        toExtract.Add(enRec);
                    }
                }
                else if (p.StartsWith("data/statdescriptions/", StringComparison.Ordinal)
                         && p.EndsWith(".csd", StringComparison.Ordinal))
                {
                    toExtract.Add(rec);
                }
                else if (p is "metadata/ui/uisettings.traditional chinese.xml" or "metadata/ui/uisettings.tencent.xml")
                {
                    toExtract.Add(rec);
                }
            }

            session.Index.Extract(toExtract, (rec, data) =>
            {
                if (rec.Path == null) return;
                string p = rec.Path.ToLowerInvariant();
                if (p.StartsWith("data/balance/traditional chinese/", StringComparison.Ordinal))
                {
                    intlTcTables[Path.GetFileNameWithoutExtension(p)] = data;
                }
                else if (p.StartsWith("data/balance/", StringComparison.Ordinal))
                {
                    intlEnTables[Path.GetFileNameWithoutExtension(p)] = data;
                }
                else if (p.StartsWith("data/statdescriptions/", StringComparison.Ordinal))
                {
                    intlCsdFiles[p] = data;
                }
                else if (p == "metadata/ui/uisettings.traditional chinese.xml")
                {
                    intlTcUiXml = data;
                }
                else if (p == "metadata/ui/uisettings.tencent.xml")
                {
                    intlTencentUiXml = data;
                }
            });
        }

        Console.WriteLine($"[提取] 完成: 繁中表 {intlTcTables.Count} 张, 英文对照表 {intlEnTables.Count} 张, 词缀文件 {intlCsdFiles.Count} 个");

        IEnumerable<byte[]> glossarySources = cnSource != null && cnSource.CsdFiles.Count > 0
            ? intlCsdFiles.Values.Concat(cnSource.CsdFiles.Values)
            : intlCsdFiles.Values;
        OfficialCsdGlossary autoGlossary = CsdLocalizer.ExtractOfficialGlossary(glossarySources);
        TextLocalizer textLocalizer = new(
            autoGlossary.SafePhraseTwToCn,
            options.CustomGlossaryPath,
            autoGlossary.KeywordToCnLabel,
            autoGlossary.KeywordPairToCnLabel);
        Console.WriteLine($"[术语] 从官方 .csd 自动提炼精确 Keyword 映射 {autoGlossary.KeywordToCnLabel.Count} 条、精确配对 {autoGlossary.KeywordPairToCnLabel?.Count ?? 0} 条、安全长专有名词 {autoGlossary.SafePhraseTwToCn.Count} 条，总前置规则 {textLocalizer.PreRuleCount} 条");

        Dictionary<string, byte[]> patchFiles = new(StringComparer.OrdinalIgnoreCase);
        PatchBuildReport report = new()
        {
            Mode = cnSource != null ? "CN-Source 精确合并模式（缺失项自动兜底）" : "Offline 离线构建模式（原生官简 CSD + 术语词典转换）",
            CnSourceDescription = cnSource?.SourceKind,
            TargetGgpkPath = target.DisplayPath,
            OutputZipPath = options.OutputZipPath,
            FontSetting = options.PatchUiFontSettings ? (options.FontOptions ?? UiFontOptions.Default).Describe() : "未修改字体配置",
            AutoExtractedGlossaryTerms = autoGlossary.KeywordToCnLabel.Count + autoGlossary.SafePhraseTwToCn.Count
        };

        Console.WriteLine("[构建] 正在合并 data/statdescriptions/**/*.csd ...");
        foreach ((string relPath, byte[] intlBytes) in intlCsdFiles.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            byte[]? cnBytes = null;
            cnSource?.CsdFiles.TryGetValue(relPath, out cnBytes);

            (byte[] patchedCsd, CsdMergeStats stats) = CsdLocalizer.LocalizeToTraditionalSlot(intlBytes, cnBytes, textLocalizer);
            report.CsdFilesProcessed++;
            report.CsdBlocksFromExternalCn += stats.FromExternalCnSource;
            report.CsdBlocksFromBuiltinSc += stats.FromBuiltinSimplifiedChinese;
            report.CsdBlocksFromFallback += stats.FallbackConvertedFromTc;

            if (!patchedCsd.AsSpan().SequenceEqual(intlBytes))
            {
                patchFiles[relPath] = patchedCsd;
            }
        }
        Console.WriteLine($"[构建] .csd 合并完成: 修改 {patchFiles.Count} 个文件 (外部国服块={report.CsdBlocksFromExternalCn}, 国际服自带官简块={report.CsdBlocksFromBuiltinSc}, 兜底转换块={report.CsdBlocksFromFallback})");

        Console.WriteLine("[构建] 正在合并 data/balance/traditional chinese/*.datc64 ...");
        DatMergeContext? mergeContext = cnSource != null
            ? new DatMergeContext(intlEnTables, cnSource.DatTables)
            : null;
        foreach ((string tableName, byte[] tcBytes) in intlTcTables.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            byte[] enBytes = intlEnTables.TryGetValue(tableName, out byte[]? foundEn) ? foundEn : tcBytes;
            byte[]? cnBytes = null;
            cnSource?.DatTables.TryGetValue(tableName, out cnBytes);

            (byte[] patchedDat, DatMergeStats stats) = DatMerger.MergeTable(
                tableName, enBytes, tcBytes, cnBytes, schemaRegistry, textLocalizer, mergeContext);

            report.DatTablesProcessed++;
            report.TableDetails.Add(stats);

            if (stats.UsedCnSource) report.DatTablesFromCnSource++;
            report.DatCellsFromCnSource += stats.CellsFromCnSource;
            report.DatCellsFromFallback += stats.CellsFromFallback;

            if (stats.Modified)
            {
                report.DatTablesModified++;
                patchFiles[$"data/balance/traditional chinese/{tableName}.datc64"] = patchedDat;
            }
        }
        Console.WriteLine($"[构建] .datc64 合并完成: 修改 {report.DatTablesModified}/{report.DatTablesProcessed} 张表 (国服直提单元格={report.DatCellsFromCnSource:N0}, 离线兜底单元格={report.DatCellsFromFallback:N0})");

        if (options.PatchUiFontSettings && intlTcUiXml != null)
        {
            byte[]? tencentXml = cnSource?.UiSettingsTencentXml ?? intlTencentUiXml;
            UiFontPatchPlan fontPlan = UiSettingsLocalizer.BuildUiFontPatchPlan(
                intlTcUiXml,
                tencentXml,
                assetPath => existingAssetsLower.Contains(assetPath),
                options.FontOptions);

            report.FontSetting = fontPlan.AppliedDescription;
            if (fontPlan.PatchedUiXmlBytes != null)
            {
                patchFiles["metadata/ui/uisettings.traditional chinese.xml"] = fontPlan.PatchedUiXmlBytes;
                report.UiFontSettingsPatched = true;
            }

            if (!string.IsNullOrWhiteSpace(fontPlan.CustomFontSlotPath) && fontPlan.CustomFontBytes != null)
            {
                patchFiles[fontPlan.CustomFontSlotPath] = fontPlan.CustomFontBytes;
                report.CustomFontSlotPath = fontPlan.CustomFontSlotPath;
            }

            Console.WriteLine($"[构建] UI 字体方案: {fontPlan.AppliedDescription}");
        }

        string? outDir = Path.GetDirectoryName(Path.GetFullPath(options.OutputZipPath));
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        if (File.Exists(options.OutputZipPath))
        {
            File.Delete(options.OutputZipPath);
        }

        using (ZipArchive archive = ZipFile.Open(options.OutputZipPath, ZipArchiveMode.Create))
        {
            foreach ((string internalPath, byte[] data) in patchFiles.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                ZipArchiveEntry entry = archive.CreateEntry(internalPath, CompressionLevel.Optimal);
                using Stream entryStream = entry.Open();
                entryStream.Write(data, 0, data.Length);
            }
        }

        sw.Stop();
        report.ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2);
        report.TotalFilesInPatchZip = patchFiles.Count;

        UTF8Encoding utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        string baseName = Path.Combine(outDir ?? ".", Path.GetFileNameWithoutExtension(options.OutputZipPath));
        File.WriteAllText(baseName + ".report.json", JsonSerializer.Serialize(report, PrettyJson), utf8NoBom);
        File.WriteAllText(baseName + ".extracted-glossary.json",
            JsonSerializer.Serialize(new
            {
                KeywordToCnLabel = autoGlossary.KeywordToCnLabel.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(kv => kv.Key, kv => kv.Value),
                SafePhraseTwToCn = autoGlossary.SafePhraseTwToCn.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value)
            }, PrettyJson),
            utf8NoBom);

        Console.WriteLine($"[完成] 补丁包已生成: {options.OutputZipPath} ({new FileInfo(options.OutputZipPath).Length / 1024.0 / 1024.0:F2} MB, 共 {patchFiles.Count} 个文件, 耗时 {report.ElapsedSeconds}s)");
        return report;
    }

    public static UiFontPatchPlan PrepareBuiltPatchZipWithFontOverride(
        string targetClientPath,
        string sourcePatchZipPath,
        string outputZipPath,
        UiFontOptions fontOptions)
    {
        ClientTarget target = ClientTarget.Resolve(targetClientPath);
        byte[]? intlTcUiXml = null;
        byte[]? intlTencentUiXml = null;
        HashSet<string> existingAssetsLower = new(StringComparer.OrdinalIgnoreCase);

        using (ClientIndexSession session = target.OpenReadOnly())
        {
            session.Index.ParsePaths();
            List<ManagedFileRecord> toExtract = [];

            foreach (ManagedFileRecord rec in session.Index.Files.Values)
            {
                if (rec.Path == null) continue;
                string p = rec.Path.ToLowerInvariant();
                if (p.StartsWith("art/2dart/fonts/", StringComparison.Ordinal))
                {
                    existingAssetsLower.Add(p);
                }
                else if (p is "metadata/ui/uisettings.traditional chinese.xml" or "metadata/ui/uisettings.tencent.xml")
                {
                    toExtract.Add(rec);
                }
            }

            session.Index.Extract(toExtract, (rec, data) =>
            {
                if (rec.Path == null) return;
                string p = rec.Path.ToLowerInvariant();
                if (p == "metadata/ui/uisettings.traditional chinese.xml")
                {
                    intlTcUiXml = data;
                }
                else if (p == "metadata/ui/uisettings.tencent.xml")
                {
                    intlTencentUiXml = data;
                }
            });
        }

        if (intlTcUiXml == null)
        {
            throw new InvalidDataException("未在目标客户端中找到 metadata/ui/uisettings.traditional chinese.xml，无法重打字体配置。");
        }

        UiFontPatchPlan fontPlan = UiSettingsLocalizer.BuildUiFontPatchPlan(
            intlTcUiXml,
            intlTencentUiXml,
            assetPath => existingAssetsLower.Contains(assetPath),
            fontOptions);

        string? outDir = Path.GetDirectoryName(Path.GetFullPath(outputZipPath));
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }
        if (File.Exists(outputZipPath))
        {
            File.Delete(outputZipPath);
        }

        HashSet<string> excludedSlots = new(StringComparer.OrdinalIgnoreCase)
        {
            "metadata/ui/uisettings.traditional chinese.xml"
        };
        foreach (var candidate in UiSettingsLocalizer.CustomFontSlotCandidates)
        {
            excludedSlots.Add(candidate.NormalizedLowerPath);
        }

        using (ZipArchive srcArchive = ZipFile.OpenRead(sourcePatchZipPath))
        using (ZipArchive dstArchive = ZipFile.Open(outputZipPath, ZipArchiveMode.Create))
        {
            foreach (ZipArchiveEntry entry in srcArchive.Entries)
            {
                if (entry.Length == 0 || string.IsNullOrEmpty(entry.Name)) continue;
                string normalized = entry.FullName.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
                if (excludedSlots.Contains(normalized)) continue;

                ZipArchiveEntry dstEntry = dstArchive.CreateEntry(normalized, CompressionLevel.Optimal);
                using Stream srcStream = entry.Open();
                using Stream dstStream = dstEntry.Open();
                srcStream.CopyTo(dstStream);
            }

            if (fontPlan.PatchedUiXmlBytes != null)
            {
                ZipArchiveEntry xmlEntry = dstArchive.CreateEntry("metadata/ui/uisettings.traditional chinese.xml", CompressionLevel.Optimal);
                using Stream dstStream = xmlEntry.Open();
                dstStream.Write(fontPlan.PatchedUiXmlBytes, 0, fontPlan.PatchedUiXmlBytes.Length);
            }

            if (!string.IsNullOrWhiteSpace(fontPlan.CustomFontSlotPath) && fontPlan.CustomFontBytes != null)
            {
                ZipArchiveEntry fontEntry = dstArchive.CreateEntry(fontPlan.CustomFontSlotPath, CompressionLevel.Optimal);
                using Stream dstStream = fontEntry.Open();
                dstStream.Write(fontPlan.CustomFontBytes, 0, fontPlan.CustomFontBytes.Length);
            }
        }

        Console.WriteLine($"[构建] 已为补丁包应用 UI 字体方案: {fontPlan.AppliedDescription}");
        return fontPlan;
    }

    private static Task<DatSchemaRegistry?> LoadOrFetchSchemaAsync(string? schemaPath, bool autoDownload)
        => LoadOrFetchSchemaAsync(schemaPath, autoDownload, httpHandler: null);

    internal static async Task<DatSchemaRegistry?> LoadOrFetchSchemaAsync(
        string? schemaPath,
        bool autoDownload,
        HttpMessageHandler? httpHandler)
    {
        bool isExplicitPath = !string.IsNullOrWhiteSpace(schemaPath);
        string resolvedPath = isExplicitPath
            ? schemaPath!
            : Path.Combine(AppContext.BaseDirectory, "schema.min.json");

        if (!isExplicitPath && !File.Exists(resolvedPath) && File.Exists(Path.Combine(Environment.CurrentDirectory, "schema.min.json")))
        {
            resolvedPath = Path.Combine(Environment.CurrentDirectory, "schema.min.json");
        }

        if (autoDownload && !isExplicitPath)
        {
            await EnsureLatestSchemaAsync(resolvedPath, httpHandler);
        }
        else if (!File.Exists(resolvedPath) && autoDownload)
        {
            await EnsureLatestSchemaAsync(resolvedPath, httpHandler);
        }

        if (!File.Exists(resolvedPath))
        {
            Console.WriteLine("[警告] 未提供 schema.min.json，将完全使用双语差分自动列发现器。");
            return null;
        }

        DatSchemaRegistry reg = DatSchemaRegistry.LoadFromFile(resolvedPath);
        Console.WriteLine($"[Schema] 已加载 PoE2 表定义: {reg.Count} 张 ({resolvedPath})");
        return reg;
    }

    internal static async Task EnsureLatestSchemaAsync(string resolvedPath, HttpMessageHandler? httpHandler)
    {
        bool localExists = File.Exists(resolvedPath);
        using HttpClient http = httpHandler != null
            ? new HttpClient(httpHandler, disposeHandler: false)
            : new HttpClient();
        http.Timeout = Timeout.InfiniteTimeSpan;
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Poe2CnPatcher/1.6");

        int preferredIndex = -1;

        if (localExists)
        {
            bool headSucceeded = false;
            string lastHeadError = string.Empty;

            for (int i = 0; i < SchemaDownloadSources.Length; i++)
            {
                var source = SchemaDownloadSources[i];
                int headTimeoutSec = i == 0 ? 10 : 8;
                try
                {
                    using CancellationTokenSource headCts = new(TimeSpan.FromSeconds(headTimeoutSec));
                    using HttpRequestMessage headReq = new(HttpMethod.Head, source.Url);
                    using HttpResponseMessage headResp = await http.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, headCts.Token);
                    if (!headResp.IsSuccessStatusCode)
                    {
                        lastHeadError = $"{source.Label} HTTP {(int)headResp.StatusCode}";
                        continue;
                    }

                    headSucceeded = true;
                    preferredIndex = i;

                    long? remoteLen = headResp.Content.Headers.ContentLength;
                    DateTimeOffset? remoteLastMod = headResp.Content.Headers.LastModified;
                    FileInfo localInfo = new(resolvedPath);

                    bool sizeMatches = remoteLen.HasValue && localInfo.Length == remoteLen.Value;
                    bool dateUpToDate = remoteLastMod.HasValue && localInfo.LastWriteTimeUtc >= remoteLastMod.Value.UtcDateTime.AddSeconds(-2);

                    if (sizeMatches && (!remoteLastMod.HasValue || dateUpToDate))
                    {
                        Console.WriteLine("[Schema] 本地 schema.min.json 已是最新版本。");
                        return;
                    }

                    Console.WriteLine("[Schema] 检测到 poe-tool-dev/dat-schema 有新版表定义，正在自动更新...");
                    break;
                }
                catch (Exception ex)
                {
                    lastHeadError = $"{source.Label}: {ex.Message}";
                }
            }

            if (!headSucceeded)
            {
                Console.WriteLine($"[Schema] 检查更新跳过 ({lastHeadError})，继续使用本地 schema.min.json");
                return;
            }
        }
        else
        {
            Console.WriteLine("[Schema] 本地未找到 schema.min.json，正在从 poe-tool-dev/dat-schema 自动拉取...");
        }

        List<int> order = new(SchemaDownloadSources.Length);
        if (preferredIndex >= 0)
        {
            order.Add(preferredIndex);
        }
        for (int i = 0; i < SchemaDownloadSources.Length; i++)
        {
            if (i != preferredIndex)
            {
                order.Add(i);
            }
        }

        string lastError = string.Empty;
        for (int attempt = 0; attempt < order.Count; attempt++)
        {
            int idx = order[attempt];
            var source = SchemaDownloadSources[idx];
            if (attempt > 0)
            {
                Console.WriteLine($"[Schema] 正在尝试{source.Label}拉取 schema.min.json...");
            }

            try
            {
                using CancellationTokenSource getCts = new(TimeSpan.FromSeconds(source.TimeoutSeconds));
                using HttpResponseMessage resp = await http.GetAsync(source.Url, HttpCompletionOption.ResponseContentRead, getCts.Token);
                resp.EnsureSuccessStatusCode();
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(getCts.Token);
                DateTimeOffset? remoteLastMod = resp.Content.Headers.LastModified;

                string jsonText = Encoding.UTF8.GetString(bytes);
                DatSchemaRegistry validated = DatSchemaRegistry.LoadFromJson(jsonText);
                if (validated.Count == 0)
                {
                    throw new InvalidDataException("下载的 schema.min.json 不包含任何有效 PoE2 表定义。");
                }

                string? dir = Path.GetDirectoryName(Path.GetFullPath(resolvedPath));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                string tmpPath = resolvedPath + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(tmpPath, bytes);
                    if (remoteLastMod.HasValue)
                    {
                        File.SetLastWriteTimeUtc(tmpPath, remoteLastMod.Value.UtcDateTime);
                    }
                    File.Move(tmpPath, resolvedPath, overwrite: true);
                }
                catch
                {
                    try
                    {
                        if (File.Exists(tmpPath)) File.Delete(tmpPath);
                    }
                    catch
                    {
                    }
                    throw;
                }

                Console.WriteLine(localExists
                    ? $"[Schema] 已通过{source.Label}更新至最新版 ({bytes.Length:N0} bytes, {validated.Count} 张表) -> {resolvedPath}"
                    : $"[Schema] 已通过{source.Label}下载成功 ({bytes.Length:N0} bytes, {validated.Count} 张表) -> {resolvedPath}");
                return;
            }
            catch (Exception ex)
            {
                lastError = $"{source.Label}: {ex.Message}";
            }
        }

        Console.WriteLine(localExists
            ? $"[Schema] 自动更新失败 ({lastError})，继续使用本地 schema.min.json"
            : $"[警告] 自动下载 schema.min.json 失败 ({lastError})，将回退使用纯双语差分自动列发现器。");
    }
}
