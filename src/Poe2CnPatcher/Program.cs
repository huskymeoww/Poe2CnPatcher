using System.Diagnostics;
using System.Text;
using Poe2CnPatcher.Core;
using Poe2CnPatcher.Core.Bundles;
using Poe2CnPatcher.Core.Patch;
using Poe2CnPatcher.Core.Source;
using Poe2CnPatcher.Core.Ui;
using Poe2CnPatcher.Core.Update;

try
{
    Console.OutputEncoding = Encoding.UTF8;
}
catch
{
}

try
{
    OodleResolver.Register();
    OodleCodec.EnsureInitialized();

    return await RunInteractiveMenuAsync();
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[致命错误] 程序启动或运行异常: {ex}");
    if (!Console.IsInputRedirected)
    {
        Console.Write("按 Enter 退出...");
        Console.ReadLine();
    }
    return 1;
}

static async Task<int> RunInteractiveMenuAsync()
{
    string baseDir = AppContext.BaseDirectory;
    string? currentExePath = Environment.ProcessPath;
    Version currentVersion = AppUpdater.GetCurrentVersion();
    AppUpdater.CleanupStaleUpdateFiles(baseDir, currentExePath);

    Task<UpdateCheckResult> startupUpdateTask = AppUpdater.CheckForUpdatesAsync(timeoutSeconds: 5);

    string packFileName = CnDataSource.DefaultSourcePackFileName;
    string defaultExportOutZip = Path.Combine(baseDir, packFileName);
    GameDetectionResult detected = GamePathDetector.DetectAll(baseDir);
    ResolvedOodleInfo? oodleInfo = OodleCodec.ActiveOfficialDllInfo;
    string? defaultGlossary = File.Exists(Path.Combine(baseDir, "custom-glossary.json"))
        ? Path.Combine(baseDir, "custom-glossary.json")
        : null;
    UiFontOptions selectedFont = UiFontOptions.Default;

    if (!startupUpdateTask.IsCompleted)
    {
        Console.WriteLine("正在自动探测 GitHub / Gitee 最新版本...");
    }
    UpdateCheckResult? latestUpdateCheck = await WaitStartupUpdateCheckAsync(startupUpdateTask);
    bool hasPromptedAutoUpdate = false;

    while (true)
    {
        DetectedGamePath? primaryIntl = detected.PrimaryInternationalClient;
        DetectedGamePath? primaryCnClient = detected.PrimaryCnClient;
        List<DetectedGamePath> importablePacks = BuildImportZipCandidates(baseDir);

        Console.WriteLine();
        Console.WriteLine("=================================================================");
        Console.WriteLine($"  Poe2CnPatcher v{currentVersion} - 《流放之路2》国际服简中汉化工具");
        Console.WriteLine("=================================================================");
        PrintProjectBanner();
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

        Console.WriteLine($"  字体   : {selectedFont.Describe()}");
        Console.WriteLine($"  运行库 : {OodleCodec.ActiveEngineSummary}");

        if (defaultGlossary != null)
        {
            Console.WriteLine($"  词典   : {defaultGlossary}");
        }

        PrintUpdateStatusSection(latestUpdateCheck, currentVersion);

        if (!hasPromptedAutoUpdate && latestUpdateCheck != null && latestUpdateCheck.HasNewVersion)
        {
            hasPromptedAutoUpdate = true;
            LocalPackZipStatus packStatus = await AppUpdater.CheckLocalPackZipStatusAsync(latestUpdateCheck, baseDir);
            bool needZip = packStatus is LocalPackZipStatus.Missing or LocalPackZipStatus.Outdated;
            string promptText = needZip
                ? "是否立即下载并更新 Poe2CnPatcher.exe 与汉化包？(Y/n，直接回车更新): "
                : "是否立即下载并更新 Poe2CnPatcher.exe？（本地汉化包已是最新，自动跳过下载）(Y/n，直接回车更新): ";
            Console.Write(promptText);
            string? autoAns = Console.ReadLine();
            if (autoAns != null)
            {
                string trimmed = autoAns.Trim();
                if (trimmed.Length == 0
                    || trimmed.Equals("y", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Equals("yes", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        bool shouldExit = await ExecuteUpdateAndRestartIfNeededAsync(
                            latestUpdateCheck,
                            baseDir,
                            currentExePath,
                            updateExe: true,
                            updatePackZip: needZip,
                            forceRedownloadPackZip: false);
                        if (shouldExit)
                        {
                            return 0;
                        }
                        detected = GamePathDetector.DetectAll(baseDir);
                        importablePacks = BuildImportZipCandidates(baseDir);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[更新失败] {ex.Message}");
                    }
                }
                else
                {
                    Console.WriteLine("[提示] 已跳过本次自动更新，可随时在主菜单选 [8] 检查更新。");
                }
            }
        }

        Console.WriteLine("-----------------------------------------------------------------");
        Console.WriteLine("  [1] 国服汉化（已装国服客户端，推荐）");
        Console.WriteLine($"  [2] 导入汉化包（使用 {packFileName}，推荐）");
        Console.WriteLine("  [3] 离线汉化（无需国服，仅繁转简）");
        Console.WriteLine("  [4] 还原官方原版");
        Console.WriteLine($"  [5] 导出国服汉化包（生成 {packFileName} 分享给他人）");
        Console.WriteLine("  [6] 字体设置（国服 / 国际服 / 拖入自定义字体）");
        Console.WriteLine("  [7] 刷新检测路径");
        Console.WriteLine("  [8] 检查更新（自动优选 GitHub / Gitee 更新工具与汉化包）");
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
                    UiFontOptions? chosenFont = PromptFontOptions(selectedFont);
                    if (chosenFont == null) break;
                    selectedFont = chosenFont;
                    if (!ConfirmRisk($"即将写入国服简中汉化，字体：{selectedFont.Describe()}（自动备份原版，请先关闭游戏）")) break;
                    await BuildAndApplyInTempAsync(client, cnSrc, defaultGlossary, selectedFont);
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
                    UiFontOptions? chosenFont = PromptFontOptions(selectedFont);
                    if (chosenFont == null) break;
                    selectedFont = chosenFont;

                    if (!ConfirmRisk($"即将导入汉化包，字体：{selectedFont.Describe()}（自动备份原版，请先关闭游戏）")) break;
                    if (CnDataSource.ClassifyZip(zip) == PackZipKind.CnSourcePack)
                    {
                        await BuildAndApplyInTempAsync(client, zip, defaultGlossary, selectedFont);
                    }
                    else
                    {
                        ApplyBuiltPatchWithFont(client, zip, selectedFont);
                    }
                    break;
                }
                case "3":
                {
                    string? client = PromptClient(detected.InternationalClients);
                    if (client == null) break;
                    UiFontOptions? chosenFont = PromptFontOptions(selectedFont);
                    if (chosenFont == null) break;
                    selectedFont = chosenFont;
                    if (!ConfirmRisk($"即将写入离线汉化，字体：{selectedFont.Describe()}（自动备份原版，请先关闭游戏）")) break;
                    await BuildAndApplyInTempAsync(client, cnSourcePath: null, defaultGlossary, selectedFont);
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
                    UiFontOptions? chosenFont = PromptFontOptions(selectedFont);
                    if (chosenFont != null)
                    {
                        selectedFont = chosenFont;
                        Console.WriteLine($"[完成] 当前字体已设为：{selectedFont.Describe()}");
                        Console.WriteLine("[提示] 执行 [1] / [2] / [3] 汉化时将自动应用此字体。");
                    }
                    break;
                }
                case "7":
                {
                    detected = GamePathDetector.DetectAll(baseDir);
                    OodleCodec.EnsureInitialized(forceRefresh: true);
                    oodleInfo = OodleCodec.ActiveOfficialDllInfo;
                    PrintDetectionReport(detected, oodleInfo, baseDir);
                    break;
                }
                case "8":
                {
                    Console.WriteLine("[更新] 正在并发探测 GitHub 与 Gitee 最新 Release ...");
                    latestUpdateCheck = await AppUpdater.CheckForUpdatesAsync(timeoutSeconds: 8);
                    PrintManualUpdateProbeReport(latestUpdateCheck);
                    if (latestUpdateCheck.PreferredRelease == null)
                    {
                        break;
                    }

                    if (latestUpdateCheck.HasNewVersion)
                    {
                        PrintUpdateStatusSection(latestUpdateCheck, currentVersion);
                        LocalPackZipStatus packStatus = await AppUpdater.CheckLocalPackZipStatusAsync(latestUpdateCheck, baseDir);
                        bool needZip = packStatus is LocalPackZipStatus.Missing or LocalPackZipStatus.Outdated;
                        string targetSummary = needZip
                            ? $"Poe2CnPatcher.exe 与 {packFileName}"
                            : "Poe2CnPatcher.exe（本地汉化包已是最新，自动跳过）";
                        if (ConfirmRisk($"即将拉取 {latestUpdateCheck.PreferredRelease.TagName} 并替换 {targetSummary}"))
                        {
                            bool shouldExit = await ExecuteUpdateAndRestartIfNeededAsync(
                                latestUpdateCheck,
                                baseDir,
                                currentExePath,
                                updateExe: true,
                                updatePackZip: needZip,
                                forceRedownloadPackZip: false);
                            if (shouldExit)
                            {
                                return 0;
                            }
                        }
                    }
                    else
                    {
                        if (!string.IsNullOrWhiteSpace(latestUpdateCheck.ReleaseNotes))
                        {
                            Console.WriteLine($"最新 Release ({latestUpdateCheck.PreferredRelease.TagName}) 说明：");
                            foreach (string line in latestUpdateCheck.ReleaseNotes.Split(Environment.NewLine))
                            {
                                Console.WriteLine("  " + line);
                            }
                        }

                        LocalPackZipStatus packStatus = await AppUpdater.CheckLocalPackZipStatusAsync(latestUpdateCheck, baseDir);
                        if (packStatus == LocalPackZipStatus.UpToDate)
                        {
                            WriteColoredLine($"[完成] 当前工具 (v{currentVersion}) 与本地汉化包 ({packFileName}) 均已是最新版本，无需更新。", ConsoleColor.Green);
                        }
                        else if (packStatus == LocalPackZipStatus.Outdated)
                        {
                            if (ConfirmRisk($"检测到远端 {packFileName} 与本地不一致，将下载并更新本地汉化包"))
                            {
                                await ExecuteUpdateAndRestartIfNeededAsync(
                                    latestUpdateCheck,
                                    baseDir,
                                    currentExePath,
                                    updateExe: false,
                                    updatePackZip: true,
                                    forceRedownloadPackZip: true);
                            }
                        }
                        else if (packStatus == LocalPackZipStatus.Missing)
                        {
                            if (ConfirmRisk($"本地目录尚未放置 {packFileName}，将从优选源下载最新汉化包"))
                            {
                                await ExecuteUpdateAndRestartIfNeededAsync(
                                    latestUpdateCheck,
                                    baseDir,
                                    currentExePath,
                                    updateExe: false,
                                    updatePackZip: true,
                                    forceRedownloadPackZip: false);
                            }
                        }
                    }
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

static async Task BuildAndApplyInTempAsync(
    string clientPath,
    string? cnSourcePath,
    string? glossaryPath,
    UiFontOptions fontOptions)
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
            CustomGlossaryPath = glossaryPath,
            FontOptions = fontOptions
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

static void ApplyBuiltPatchWithFont(string clientPath, string sourcePatchZipPath, UiFontOptions fontOptions)
{
    GgpkPatcher.EnsureGameNotRunning();
    GgpkPatcher.RestoreIfCurrentlyPatched(clientPath);

    string tempDir = Path.Combine(Path.GetTempPath(), "Poe2CnPatcher", "font_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDir);
    string tempZip = Path.Combine(tempDir, "patched-with-font.zip");
    try
    {
        PatchBuilder.PrepareBuiltPatchZipWithFontOverride(clientPath, sourcePatchZipPath, tempZip, fontOptions);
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

static UiFontOptions? PromptFontOptions(UiFontOptions current)
{
    string Tag(UiFontPreset preset) => current.Preset == preset ? " [当前]" : string.Empty;

    Console.WriteLine("选择字体方案：");
    Console.WriteLine($"  1. 国服字体（方正筑紫老明朝，古典宋体）{Tag(UiFontPreset.ChinaOfficialMincho)}");
    Console.WriteLine($"  2. 国际服简体字体（思源黑体 Noto Sans SC，清晰锐利）{Tag(UiFontPreset.InternationalNotoSansSc)}");
    Console.WriteLine($"  3. 国际服原版字体（思源黑体 Noto Sans CJK TC，保持原版）{Tag(UiFontPreset.InternationalOriginalTc)}");
    string customSuffix = current.Preset == UiFontPreset.CustomFontFile
        ? $" [当前: {Path.GetFileName(current.CustomFontPath)}]"
        : string.Empty;
    Console.WriteLine($"  4. 自定义字体（支持将 .ttf / .otf / .ttc 拖入窗口）{customSuffix}");

    for (int attempt = 0; attempt < 5; attempt++)
    {
        Console.Write("回车保持当前 / 输入 1-4 / 直接拖入字体文件（q 取消）: ");
        string raw = CleanInput(Console.ReadLine());
        if (raw.Equals("q", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("[提示] 已取消。");
            return null;
        }

        if (raw.Length == 0 || raw.Equals("y", StringComparison.OrdinalIgnoreCase) || raw.Equals("yes", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"[已选择] {current.Describe()}");
            return current;
        }

        switch (raw)
        {
            case "1":
            {
                UiFontOptions opt = UiFontOptions.ChinaOfficial();
                Console.WriteLine($"[已选择] {opt.Describe()}");
                return opt;
            }
            case "2":
            {
                UiFontOptions opt = UiFontOptions.InternationalSimplified();
                Console.WriteLine($"[已选择] {opt.Describe()}");
                return opt;
            }
            case "3":
            {
                UiFontOptions opt = UiFontOptions.InternationalOriginal();
                Console.WriteLine($"[已选择] {opt.Describe()}");
                return opt;
            }
            case "4":
            {
                UiFontOptions? custom = PromptCustomFontFile(current);
                if (custom != null)
                {
                    return custom;
                }
                continue;
            }
            default:
            {

                (UiFontOptions? customOpt, string? error) = TryResolveCustomFontInput(raw);
                if (customOpt != null)
                {
                    return customOpt;
                }
                Console.WriteLine($"[无效] {error}");
                break;
            }
        }
    }

    Console.WriteLine("[提示] 多次输入无效，已返回主菜单。");
    return null;
}

static UiFontOptions? PromptCustomFontFile(UiFontOptions current)
{
    for (int attempt = 0; attempt < 5; attempt++)
    {
        string hint = current.Preset == UiFontPreset.CustomFontFile && !string.IsNullOrWhiteSpace(current.CustomFontPath)
            ? $"请拖入字体文件（.ttf / .otf / .ttc），回车复用 {Path.GetFileName(current.CustomFontPath)}（q 取消）: "
            : "请将自定义字体文件（.ttf / .otf / .ttc）拖入此窗口后回车（q 取消）: ";
        Console.Write(hint);

        string raw = CleanInput(Console.ReadLine());
        if (raw.Equals("q", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("[提示] 已取消自定义字体选择。");
            return null;
        }

        if (raw.Length == 0 && current.Preset == UiFontPreset.CustomFontFile && !string.IsNullOrWhiteSpace(current.CustomFontPath))
        {
            raw = current.CustomFontPath;
        }

        (UiFontOptions? customOpt, string? error) = TryResolveCustomFontInput(raw);
        if (customOpt != null)
        {
            return customOpt;
        }
        Console.WriteLine($"[无效] {error}");
    }

    return null;
}

static (UiFontOptions? Options, string? Error) TryResolveCustomFontInput(string rawPath)
{
    if (string.IsNullOrWhiteSpace(rawPath))
    {
        return (null, "请输入有效编号 (1-4) 或拖入 .ttf / .otf / .ttc 字体文件。");
    }

    string targetPath = rawPath;
    if (Directory.Exists(targetPath))
    {
        string? firstFont = Directory.EnumerateFiles(targetPath)
            .FirstOrDefault(FontMetadataReader.HasSupportedExtension);
        if (firstFont == null)
        {
            return (null, $"该目录下未找到 .ttf / .otf / .ttc 字体文件: {targetPath}");
        }
        targetPath = firstFont;
    }

    if (!File.Exists(targetPath))
    {
        return (null, $"未找到字体文件（或无效选项）: {rawPath}");
    }

    string fullPath = Path.GetFullPath(targetPath);
    try
    {
        FontMetadata meta = FontMetadataReader.ReadFromFile(fullPath);
        string nameDisplay = !string.IsNullOrWhiteSpace(meta.LocalizedFamilyName)
            && !string.Equals(meta.LocalizedFamilyName, meta.FamilyName, StringComparison.OrdinalIgnoreCase)
            ? $"{meta.FamilyName}（{meta.LocalizedFamilyName}）"
            : meta.FamilyName;

        Console.WriteLine("[字体解析]");
        Console.WriteLine($"  文件 : {fullPath} ({meta.FileSizeBytes / 1024.0 / 1024.0:F2} MB, {meta.Format})");
        Console.WriteLine($"  字族 : {nameDisplay}");
        Console.WriteLine($"  简中 : {meta.SampleCjkHitCount}/{meta.SampleCjkTotalCount} 常用汉字覆盖" +
                          (meta.HasSimplifiedChineseGlyphs ? "（完整）" : "（不足）"));

        if (meta.CollectionFontCount > 1)
        {
            Console.WriteLine($"[提示] 该 .ttc 集合包含 {meta.CollectionFontCount} 套字体，将默认使用首套字族「{meta.FamilyName}」。");
        }
        if (meta.IsVariableFont)
        {
            Console.WriteLine("[提示] 检测到可变字体（Variable Font），若游戏内显示偏细建议改用静态 Regular/Medium 版本。");
        }
        if (meta.ExceedsGdiFaceNameLimit)
        {
            Console.WriteLine("[提示] 该字体家族名超过 31 字符，部分系统渲染接口可能回退默认字体。");
        }
        if (!meta.HasSimplifiedChineseGlyphs)
        {
            Console.WriteLine("[警告] 该字体缺少常用简体汉字字形，进游戏后中文可能回退为默认字体！");
            if (!ConfirmRisk("仍要使用此字体"))
            {
                return (null, "已取消使用缺字字体，请更换包含简体中文的字体文件。");
            }
        }

        UiFontOptions opt = UiFontOptions.CustomFile(fullPath, meta.FamilyName, meta.LocalizedFamilyName);
        Console.WriteLine($"[已选择] {opt.Describe()}");
        return (opt, null);
    }
    catch (Exception ex)
    {
        return (null, ex.Message);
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

static async Task<UpdateCheckResult?> WaitStartupUpdateCheckAsync(Task<UpdateCheckResult> probeTask)
{
    try
    {
        Task completed = await Task.WhenAny(probeTask, Task.Delay(TimeSpan.FromSeconds(5)));
        return completed == probeTask ? await probeTask : null;
    }
    catch
    {
        return null;
    }
}

static string FormatSourceLatencies(UpdateCheckResult check)
{
    List<string> parts = [];
    foreach (ReleaseProbeResult p in check.ProbeResults.OrderBy(x => x.Succeeded ? 0 : 1).ThenBy(x => x.LatencyMs))
    {
        if (p.Succeeded)
        {
            bool isPreferred = check.PreferredRelease != null && check.PreferredRelease.Source == p.Source;
            parts.Add($"{p.SourceName} {p.LatencyMs}ms" + (isPreferred ? " [优选]" : string.Empty));
        }
        else
        {
            parts.Add($"{p.SourceName} 不可达");
        }
    }
    return string.Join(" | ", parts);
}

static void PrintUpdateStatusSection(UpdateCheckResult? check, Version currentVersion)
{
    if (check == null)
    {
        WriteColoredLine("-----------------------------------------------------------------", ConsoleColor.DarkYellow);
        WriteColoredLine("  ★ 版本更新 : 检测超时/离线（可按 [8] 手动检查更新）", ConsoleColor.DarkYellow);
        return;
    }

    if (check.PreferredRelease == null)
    {
        WriteColoredLine("-----------------------------------------------------------------", ConsoleColor.DarkYellow);
        WriteColoredLine("  ★ 版本更新 : 暂无法连接 GitHub / Gitee 更新源（可按 [8] 手动检查）", ConsoleColor.DarkYellow);
        return;
    }

    string sourcesText = FormatSourceLatencies(check);
    if (check.HasNewVersion)
    {
        WriteColoredLine("=================================================================", ConsoleColor.Green);
        WriteColoredLine(
            $"  ★ 发现新版本 {check.PreferredRelease.TagName}！（当前 v{currentVersion} | {sourcesText}）",
            ConsoleColor.Yellow,
            ConsoleColor.DarkGreen);
        WriteColoredLine("  更新说明：", ConsoleColor.Green);
        if (string.IsNullOrWhiteSpace(check.ReleaseNotes))
        {
            WriteColoredLine("    （该版本未填写更新说明）", ConsoleColor.White);
        }
        else
        {
            foreach (string line in check.ReleaseNotes.Split(Environment.NewLine))
            {
                WriteColoredLine("    " + line, ConsoleColor.Yellow);
            }
        }
        WriteColoredLine("=================================================================", ConsoleColor.Green);
    }
    else
    {
        WriteColoredLine("=================================================================", ConsoleColor.Green);
        WriteColoredLine(
            $"  ★ 版本更新 : 当前为最新版本 v{currentVersion}，无需更新（{sourcesText}）",
            ConsoleColor.Green);
        WriteColoredLine("=================================================================", ConsoleColor.Green);
    }
}

static void PrintManualUpdateProbeReport(UpdateCheckResult check)
{
    foreach (ReleaseProbeResult p in check.ProbeResults)
    {
        if (p.Succeeded)
        {
            Console.WriteLine($"  - {p.SourceName,-6} : {p.TagName} ({p.LatencyMs}ms)");
        }
        else
        {
            Console.WriteLine($"  - {p.SourceName,-6} : 检测失败 ({p.ErrorMessage})");
        }
    }

    if (check.PreferredRelease == null)
    {
        Console.WriteLine("[提示] GitHub 与 Gitee 均未能连接，请检查网络或代理后重试。");
    }
    else if (!check.HasNewVersion)
    {
        WriteColoredLine($"[完成] 当前为最新版本 v{check.CurrentVersion}，无需更新（远程最新: {check.PreferredRelease.TagName}）。", ConsoleColor.Green);
    }
}

static async Task<bool> ExecuteUpdateAndRestartIfNeededAsync(
    UpdateCheckResult check,
    string baseDir,
    string? currentExePath,
    bool updateExe,
    bool updatePackZip,
    bool forceRedownloadPackZip)
{
    UpdateApplyResult applied = await AppUpdater.DownloadAndApplyUpdateAsync(
        check,
        baseDir,
        currentExePath,
        updateExe: updateExe,
        updatePackZip: updatePackZip,
        forceRedownloadPackZip: forceRedownloadPackZip);

    if (applied.ExeUpdated && !string.IsNullOrWhiteSpace(applied.UpdatedExePath))
    {
        WriteColoredLine("[完成] 新版程序与汉化包已更新替换完成，正在自动启动新版程序...", ConsoleColor.Green);
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = applied.UpdatedExePath,
                WorkingDirectory = baseDir,
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[提示] 自动重启失败 ({ex.Message})，请关闭当前窗口后重新双击 {Path.GetFileName(applied.UpdatedExePath)}。");
            return true;
        }
    }

    if (updateExe && !AppUpdater.CanSelfReplaceExecutable(currentExePath))
    {
        Console.WriteLine("[提示] 当前非独立单文件 exe 运行环境，已跳过自动替换可执行文件。");
    }

    return false;
}

static void PrintProjectBanner()
{
    WriteColoredLine("*****************************************************************", ConsoleColor.Yellow);
    WriteColoredLine("  本项目地址：", ConsoleColor.Yellow);
    WriteColoredLine("  https://github.com/huskymeoww/Poe2CnPatcher    （科学上网，但更新最及时）", ConsoleColor.Cyan);
    WriteColoredLine("  https://gitee.com/huskymeoww/poe2-cn-patcher      （国内网站，更新可能晚十几分钟）", ConsoleColor.Cyan);
    WriteColoredLine("  建议收藏以上任一地址，出现大版本更新/出现问题时，建议看看是否有最新更新的发布（Release），使用最新的工具和汉化包", ConsoleColor.White);
    WriteColoredLine("  >>> 始终开源免费，欢迎转载，但禁止通过收费、换取积分/关注等行为交换本工具！！ <<<", ConsoleColor.Yellow, ConsoleColor.DarkRed);
    WriteColoredLine("*****************************************************************", ConsoleColor.Yellow);
}

static void WriteColoredLine(string text, ConsoleColor foreground, ConsoleColor? background = null)
{
    try
    {
        Console.ForegroundColor = foreground;
        if (background.HasValue)
        {
            Console.BackgroundColor = background.Value;
        }
        Console.WriteLine(text);
    }
    finally
    {
        Console.ResetColor();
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
