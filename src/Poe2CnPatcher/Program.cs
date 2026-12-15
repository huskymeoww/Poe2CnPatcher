using System.Text;
using Poe2CnPatcher.Core;
using Poe2CnPatcher.Core.Bundles;
using Poe2CnPatcher.Core.Patch;
using Poe2CnPatcher.Core.Source;

Console.OutputEncoding = Encoding.UTF8;
OodleResolver.Register();
OodleCodec.EnsureInitialized();

return await RunInteractiveMenuAsync();

static async Task<int> RunInteractiveMenuAsync()
{
    string baseDir = AppContext.BaseDirectory;
    string packFileName = CnDataSource.DefaultSourcePackFileName;
    string defaultExportOutZip = Path.Combine(baseDir, packFileName);
    GameDetectionResult detected = GamePathDetector.DetectAll(baseDir);
    ResolvedOodleInfo? oodleInfo = OodleCodec.ActiveOfficialDllInfo;
    string? defaultGlossary = File.Exists(Path.Combine(baseDir, "custom-glossary.json"))
        ? Path.Combine(baseDir, "custom-glossary.json")
        : null;

    while (true)
    {
        DetectedGamePath? primaryIntl = detected.PrimaryInternationalClient;
        DetectedGamePath? primaryCnClient = detected.PrimaryCnClient;
        List<DetectedGamePath> importablePacks = BuildImportZipCandidates(baseDir);

        Console.WriteLine();
        Console.WriteLine("=================================================================");
        Console.WriteLine("  Poe2CnPatcher v1.5.2 - 《流放之路2》国际服简中汉化工具");
        Console.WriteLine("=================================================================");
        if (primaryIntl != null)
        {
            string extra = detected.InternationalClients.Count > 1
                ? $"（共 {detected.InternationalClients.Count} 个，操作时可切换）"
                : string.Empty;
            Console.WriteLine($"  国际服 : {primaryIntl.Path} ({primaryIntl.Kind}){extra}");
        }
        else
        {
            Console.WriteLine("  国际服 : 未检测到（支持 GGG 独立端 / Steam / Epic，操作时可拖入）");
        }

        Console.WriteLine(primaryCnClient != null
            ? $"  国服端 : {primaryCnClient.Path} ({primaryCnClient.Kind})"
            : "  国服端 : 未检测到（可选 [2] 导入汉化包 或 [3] 离线汉化）");

        Console.WriteLine(importablePacks.Count > 0
            ? $"  汉化包 : {importablePacks[0].Path}" + (importablePacks.Count > 1 ? $"（共 {importablePacks.Count} 个）" : string.Empty)
            : $"  汉化包 : 未发现（把 {packFileName} 放在程序同级目录即可自动识别）");

        Console.WriteLine($"  运行库 : {OodleCodec.ActiveEngineSummary}");

        if (defaultGlossary != null)
        {
            Console.WriteLine($"  词典   : {defaultGlossary}");
        }

        Console.WriteLine("-----------------------------------------------------------------");
        Console.WriteLine("  [1] 国服汉化（已装国服客户端，推荐）");
        Console.WriteLine($"  [2] 导入汉化包（使用 {packFileName}，推荐）");
        Console.WriteLine("  [3] 离线汉化（无需国服，仅繁转简）");
        Console.WriteLine("  [4] 还原官方原版");
        Console.WriteLine($"  [5] 导出国服汉化包（生成 {packFileName} 分享给他人）");
        Console.WriteLine("  [6] 刷新检测路径");
        Console.WriteLine("  [0] 退出");
        Console.WriteLine("-----------------------------------------------------------------");
        Console.Write("请输入编号并按 Enter: ");

        string? choice = Console.ReadLine()?.Trim().Trim('\uFEFF');
        if (string.IsNullOrEmpty(choice) || choice == "0")
        {
            return 0;
        }

        Console.WriteLine();
        try
        {
            switch (choice)
            {
                case "1":
                {
                    string? client = PromptClient(detected.InternationalClients);
                    if (client == null) break;
                    string? cnSrc = PromptCnSource(detected.CnSources, allowZip: true);
                    if (cnSrc == null) break;
                    if (!ConfirmRisk("即将写入国服简中汉化（自动备份原版，请先关闭游戏）")) break;
                    await BuildAndApplyInTempAsync(client, cnSrc, defaultGlossary);
                    break;
                }
                case "2":
                {
                    string? client = PromptClient(detected.InternationalClients);
                    if (client == null) break;
                    string? zip = PromptFromCandidates(
                        $"选择汉化包（{packFileName}）",
                        importablePacks,
                        ValidateAnyPackZip);
                    if (zip == null) break;

                    if (!ConfirmRisk("即将导入汉化包（自动备份原版，请先关闭游戏）")) break;
                    if (CnDataSource.ClassifyZip(zip) == PackZipKind.CnSourcePack)
                    {
                        await BuildAndApplyInTempAsync(client, zip, defaultGlossary);
                    }
                    else
                    {
                        GgpkPatcher.ApplyPatchZip(client, zip);
                    }
                    break;
                }
                case "3":
                {
                    string? client = PromptClient(detected.InternationalClients);
                    if (client == null) break;
                    if (!ConfirmRisk("即将写入离线汉化（自动备份原版，请先关闭游戏）")) break;
                    await BuildAndApplyInTempAsync(client, cnSourcePath: null, defaultGlossary);
                    break;
                }
                case "4":
                {
                    List<DetectedGamePath> restoreCandidates = BuildRestoreCandidates(detected.InternationalClients);
                    if (restoreCandidates.Count == 0)
                    {
                        Console.WriteLine("[提示] 检测到的客户端里没有找到备份，可拖入游戏目录或 Poe2CnPatcher.bak 文件夹。");
                    }
                    string? client = PromptFromCandidates(
                        "选择要还原的国际服客户端",
                        restoreCandidates.Count > 0 ? restoreCandidates : detected.InternationalClients,
                        ValidateRestorableClient);
                    if (client == null) break;
                    if (!ConfirmRisk("即将还原为官方原版（请先关闭游戏）")) break;
                    GgpkPatcher.RestoreOriginal(client);
                    break;
                }
                case "5":
                {
                    string? cnSrc = PromptCnSource(detected.CnSources, allowZip: false);
                    if (cnSrc == null) break;
                    string outPack = PromptOutputPath("导出保存路径", defaultExportOutZip);
                    CnDataSource src = CnDataSource.Load(cnSrc);
                    Console.WriteLine($"[提取国服] 简中表 {src.DatTables.Count} 张, 词缀文件 {src.CsdFiles.Count} 个");
                    src.ExportPortablePack(outPack);
                    Console.WriteLine($"[完成] 已导出 -> {outPack}");
                    Console.WriteLine("[提示] 将此文件放在 Poe2CnPatcher.exe 同级目录，选 [2] 即可直接导入。");
                    break;
                }
                case "6":
                {
                    detected = GamePathDetector.DetectAll(baseDir);
                    OodleCodec.EnsureInitialized(forceRefresh: true);
                    oodleInfo = OodleCodec.ActiveOfficialDllInfo;
                    PrintDetectionReport(detected, oodleInfo, baseDir);
                    break;
                }
                default:
                    Console.WriteLine("[提示] 无效编号，请重新输入。");
                    break;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[错误] {ex.Message}");
        }

        detected = GamePathDetector.DetectAll(baseDir);
        Console.WriteLine();
        Console.Write("按 Enter 返回主菜单...");
        Console.ReadLine();
    }
}

static async Task BuildAndApplyInTempAsync(string clientPath, string? cnSourcePath, string? glossaryPath)
{
    GgpkPatcher.EnsureGameNotRunning();
    GgpkPatcher.RestoreIfCurrentlyPatched(clientPath);

    string tempDir = Path.Combine(Path.GetTempPath(), "Poe2CnPatcher", "build_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDir);
    string tempZip = Path.Combine(tempDir, CnDataSource.DefaultSourcePackFileName);
    try
    {
        await PatchBuilder.BuildAsync(new PatchBuildOptions
        {
            TargetGgpkPath = clientPath,
            CnSourcePath = cnSourcePath,
            OutputZipPath = tempZip,
            CustomGlossaryPath = glossaryPath
        });
        GgpkPatcher.ApplyPatchZip(clientPath, tempZip);
    }
    finally
    {
        try
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }
}

static List<DetectedGamePath> BuildImportZipCandidates(string baseDir)
{
    List<DetectedGamePath> list = [];
    HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

    foreach (string zip in GamePathDetector.FindAllImportableZips(baseDir))
    {
        if (!seen.Add(zip)) continue;
        string time = File.GetLastWriteTime(zip).ToString("yyyy-MM-dd HH:mm");
        string kind = CnDataSource.ClassifyZip(zip) switch
        {
            PackZipKind.CnSourcePack => $"国服汉化包, {time}",
            PackZipKind.BuiltPatch => $"已构建补丁, {time}",
            _ => $"词缀补丁, {time}"
        };
        list.Add(new DetectedGamePath(zip, kind, "自动识别"));
    }

    return list;
}

static string? PromptClient(IReadOnlyList<DetectedGamePath> candidates)
    => PromptFromCandidates("选择国际服客户端（独立端 / Steam / Epic）", candidates, ValidateClientInput);

static string? PromptCnSource(IReadOnlyList<DetectedGamePath> candidates, bool allowZip)
{
    List<DetectedGamePath> filtered = allowZip
        ? candidates.ToList()
        : candidates.Where(c => !c.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToList();
    string label = allowZip
        ? $"选择国服客户端或汉化包（{CnDataSource.DefaultSourcePackFileName}）"
        : "选择本机国服客户端";
    return PromptFromCandidates(label, filtered, p => ValidateCnSourceInput(p, allowZip));
}

static string? PromptFromCandidates(
    string label,
    IReadOnlyList<DetectedGamePath> candidates,
    Func<string, (string? Value, string? Error)> validate)
{
    if (candidates.Count > 0)
    {
        Console.WriteLine($"{label}：");
        for (int i = 0; i < candidates.Count; i++)
        {
            string tag = i == 0 ? " [默认]" : string.Empty;
            Console.WriteLine($"  {i + 1}. {candidates[i].Path} ({candidates[i].Kind}){tag}");
        }
    }

    for (int attempt = 0; attempt < 5; attempt++)
    {
        Console.Write(candidates.Count > 0
            ? "回车使用默认 / 输入编号 / 拖入路径（q 取消）: "
            : $"请拖入{label}后回车（q 取消）: ");

        string raw = CleanInput(Console.ReadLine());
        if (raw.Equals("q", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("[提示] 已取消。");
            return null;
        }

        string candidatePath;
        if (raw.Length == 0 || raw.Equals("y", StringComparison.OrdinalIgnoreCase) || raw.Equals("yes", StringComparison.OrdinalIgnoreCase))
        {
            if (candidates.Count == 0)
            {
                Console.WriteLine("[提示] 未检测到默认值，请拖入路径。");
                continue;
            }
            candidatePath = candidates[0].Path;
        }
        else if (int.TryParse(raw, out int idx) && idx >= 1 && idx <= candidates.Count)
        {
            candidatePath = candidates[idx - 1].Path;
        }
        else
        {
            candidatePath = raw;
        }

        (string? value, string? error) = validate(candidatePath);
        if (value != null)
        {
            Console.WriteLine($"[已选择] {value}");
            return value;
        }
        Console.WriteLine($"[无效] {error}");
    }

    Console.WriteLine("[提示] 多次输入无效，已返回主菜单。");
    return null;
}

static string PromptOutputPath(string label, string defaultValue)
{
    Console.Write($"{label} [回车默认: {defaultValue}]: ");
    string raw = CleanInput(Console.ReadLine());
    if (raw.Length == 0 || raw.Equals("y", StringComparison.OrdinalIgnoreCase) || raw.Equals("yes", StringComparison.OrdinalIgnoreCase))
    {
        return defaultValue;
    }
    if (Directory.Exists(raw))
    {
        return Path.Combine(raw, Path.GetFileName(defaultValue));
    }
    return raw;
}

static string CleanInput(string? raw)
{
    string s = (raw ?? string.Empty).Trim().Trim('\uFEFF').Trim();
    if (s.StartsWith("& ", StringComparison.Ordinal))
    {
        s = s[2..].Trim();
    }
    return s.Trim('"', '\'').Trim();
}

static (string? Value, string? Error) ValidateClientInput(string path)
{
    try
    {
        ClientTarget target = ClientTarget.Resolve(NormalizeClientPath(path));
        return (target.IsStandaloneGgpk ? target.GgpkPath : target.GameRootDir, null);
    }
    catch (Exception ex)
    {
        return (null, ex.Message);
    }
}

static (string? Value, string? Error) ValidateRestorableClient(string path)
{
    (string? value, string? error) = ValidateClientInput(path);
    if (value == null) return (null, error);
    ClientTarget target = ClientTarget.Resolve(value);
    string bak = Path.Combine(target.GameRootDir, "Poe2CnPatcher.bak", "original_index.bin");
    if (!File.Exists(bak))
    {
        return (null, $"未找到备份文件 {bak}（可能未曾用本工具汉化过；Steam / Epic 可验证文件完整性恢复）。");
    }
    return (value, null);
}

static List<DetectedGamePath> BuildRestoreCandidates(IReadOnlyList<DetectedGamePath> clients)
{
    List<DetectedGamePath> result = [];
    foreach (DetectedGamePath c in clients)
    {
        try
        {
            ClientTarget t = ClientTarget.Resolve(c.Path);
            string bakFile = Path.Combine(t.GameRootDir, "Poe2CnPatcher.bak", "original_index.bin");
            if (File.Exists(bakFile))
            {
                result.Add(c with { Kind = $"{c.Kind}，备份于 {File.GetLastWriteTime(bakFile):yyyy-MM-dd HH:mm}" });
            }
        }
        catch
        {
        }
    }
    return result;
}

static (string? Value, string? Error) ValidateCnSourceInput(string path, bool allowZip)
{
    if (File.Exists(path))
    {
        string full = Path.GetFullPath(path);
        if (full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            if (!allowZip)
            {
                return (null, "导出需要本机国服客户端目录，不能选 ZIP 文件。");
            }
            return CnDataSource.ClassifyZip(full) switch
            {
                PackZipKind.CnSourcePack or PackZipKind.CsdOnly => (full, null),
                PackZipKind.BuiltPatch => (null, "这是直接注入型汉化包，请回主菜单选 [2] 导入。"),
                _ => (null, "该 ZIP 中未包含有效汉化数据。")
            };
        }
        if (full.EndsWith(".ggpk", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(full).Equals("_.index.bin", StringComparison.OrdinalIgnoreCase))
        {
            return (full, null);
        }
        return (null, $"不支持的文件类型: {full}");
    }

    if (Directory.Exists(path))
    {
        string full = Path.GetFullPath(path).TrimEnd('\\', '/');
        if (File.Exists(Path.Combine(full, "Content.ggpk"))
            || File.Exists(Path.Combine(full, "Bundles2", "_.index.bin"))
            || File.Exists(Path.Combine(full, "_.index.bin")))
        {
            return (full, null);
        }
        if (allowZip)
        {
            string? pack = GamePathDetector.FindPortableCnPacks(full, includeCurrentDirectory: false).FirstOrDefault();
            if (pack != null) return (pack, null);
        }
        return (null, $"未在该目录找到国服客户端{(allowZip ? "或汉化包" : string.Empty)}: {full}");
    }

    return (null, $"路径不存在: {path}");
}

static (string? Value, string? Error) ValidateAnyPackZip(string path)
{
    if (Directory.Exists(path))
    {
        string? zip = GamePathDetector.FindAllImportableZips(path, includeCurrentDirectory: false).FirstOrDefault();
        if (zip != null) return (zip, null);
        return (null, $"该目录下未找到有效汉化包: {path}");
    }

    if (!File.Exists(path) || !path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
    {
        return (null, $"未找到 ZIP 文件: {path}");
    }

    string full = Path.GetFullPath(path);
    return CnDataSource.ClassifyZip(full) == PackZipKind.Unknown
        ? (null, "该 ZIP 不是有效的汉化包。")
        : (full, null);
}

static void PrintDetectionReport(GameDetectionResult result, ResolvedOodleInfo? oodleInfo, string baseDir)
{
    Console.WriteLine("=== 本机路径与汉化包检测结果 ===");

    Console.WriteLine("\n[国际服客户端]");
    if (result.InternationalClients.Count == 0)
    {
        Console.WriteLine("  (未检测到)");
    }
    else
    {
        for (int i = 0; i < result.InternationalClients.Count; i++)
        {
            DetectedGamePath item = result.InternationalClients[i];
            string tag = i == 0 ? " [默认]" : string.Empty;
            Console.WriteLine($"  {i + 1}. {item.Path}{tag}");
            Console.WriteLine($"     {item.Kind} | {item.DiscoverySource}");
        }
    }

    List<DetectedGamePath> cnClients = result.CnClientSources.ToList();
    Console.WriteLine("\n[国服客户端]");
    if (cnClients.Count == 0)
    {
        Console.WriteLine("  (未检测到)");
    }
    else
    {
        for (int i = 0; i < cnClients.Count; i++)
        {
            DetectedGamePath item = cnClients[i];
            string tag = i == 0 ? " [默认]" : string.Empty;
            Console.WriteLine($"  {i + 1}. {item.Path}{tag}");
            Console.WriteLine($"     {item.Kind} | {item.DiscoverySource}");
        }
    }

    List<DetectedGamePath> packs = BuildImportZipCandidates(baseDir);
    Console.WriteLine($"\n[本地汉化包 ({CnDataSource.DefaultSourcePackFileName})]");
    if (packs.Count == 0)
    {
        Console.WriteLine("  (未检测到)");
    }
    else
    {
        for (int i = 0; i < packs.Count; i++)
        {
            DetectedGamePath item = packs[i];
            string tag = i == 0 ? " [默认]" : string.Empty;
            Console.WriteLine($"  {i + 1}. {item.Path}{tag}");
            Console.WriteLine($"     {item.Kind}");
        }
    }

    Console.WriteLine("\n[Oodle 运行库]");
    if (oodleInfo == null)
    {
        Console.WriteLine("  当前使用: 内置纯开源 Oodle 引擎（零依赖开箱即用，无需额外下载 oo2core.dll）");
        Console.WriteLine("  可选优化: 若程序同级目录放入 64 位 oo2core_8/9_win64.dll，可自动启用官方压缩以减小写入体积");
    }
    else
    {
        Console.WriteLine($"  1. {oodleInfo.Path}");
        Console.WriteLine($"     来源: {oodleInfo.DiscoverySource}");
    }
}

static bool ConfirmRisk(string message)
{
    Console.Write($"[确认] {message}，是否继续？(y/N): ");
    string? ans = Console.ReadLine()?.Trim();
    return string.Equals(ans, "y", StringComparison.OrdinalIgnoreCase)
        || string.Equals(ans, "yes", StringComparison.OrdinalIgnoreCase);
}

static string NormalizeClientPath(string inputPath)
{
    string trimmed = CleanInput(inputPath);
    if (Directory.Exists(trimmed))
    {
        string ggpkInside = Path.Combine(trimmed, "Content.ggpk");
        if (File.Exists(ggpkInside))
        {
            return ggpkInside;
        }
    }
    return trimmed;
}
