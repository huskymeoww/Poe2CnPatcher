using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LibGGPK3.Records;
using Poe2CnPatcher.Core.Bundles;
using Poe2CnPatcher.Core.Source;
using GgpkFileRecord = LibGGPK3.Records.FileRecord;

namespace Poe2CnPatcher.Core.Patch;

public sealed class HostBundleBackupEntry
{
    public string RelativePath { get; set; } = string.Empty;

    public string BackupFileName { get; set; } = string.Empty;

    public string OriginalSha256 { get; set; } = string.Empty;

    public long OriginalSize { get; set; }

    public string? LastPatchedSha256 { get; set; }
}

public sealed class GgpkBackupMetadata
{
    public string CreatedAtUtc { get; set; } = string.Empty;
    public string LastPatchedAtUtc { get; set; } = string.Empty;
    public string ClientKind { get; set; } = "StandaloneGgpk";
    public string GgpkPath { get; set; } = string.Empty;
    public string OriginalIndexSha256 { get; set; } = string.Empty;
    public long OriginalIndexSize { get; set; }
    public string? LastPatchedIndexSha256 { get; set; }
    public string? LastPatchZipPath { get; set; }

    public List<string> CreatedCustomBundles { get; set; } = [];

    public List<HostBundleBackupEntry> HostBundleBackups { get; set; } = [];

    public Dictionary<string, string> PreservedSubDirHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public static class GgpkPatcher
{
    private const string BackupFolderName = "Poe2CnPatcher.bak";
    private const string OriginalIndexFileName = "original_index.bin";
    private const string BackupMetaFileName = "backup_meta.json";

    private const int MaxHostUncompressedBytes = 180 * 1024 * 1024;

    private const string PreferredHostBundlePath = "Folders/metadata/ui.bundle.bin";

    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    public static void EnsureGameNotRunning()
    {
        string[] gameNames =
        [
            "PathOfExile",
            "PathOfExile_x64",
            "PathOfExileSteam",
            "PathOfExile_x64Steam",
            "PathOfExileEpic",
            "PathOfExile_x64Epic",
            "PathOfExileEGS",
            "PathOfExile_x64EGS"
        ];
        foreach (string name in gameNames)
        {
            if (Process.GetProcessesByName(name).Length > 0)
            {
                throw new InvalidOperationException(
                    $"检测到游戏进程 {name}.exe 正在运行！请先完全关闭《流放之路2》客户端及启动器，再执行补丁注入或还原。");
            }
        }
    }

    public static bool RestoreIfCurrentlyPatched(string targetPath)
        => RestoreIfCurrentlyPatchedCore(targetPath, skipProcessCheck: false);

    internal static bool RestoreIfCurrentlyPatchedCore(string targetPath, bool skipProcessCheck)
    {
        ClientTarget target = ClientTarget.Resolve(targetPath);
        string backupDir = Path.Combine(target.GameRootDir, BackupFolderName);
        string backupIndexPath = Path.Combine(backupDir, OriginalIndexFileName);
        string backupMetaPath = Path.Combine(backupDir, BackupMetaFileName);

        if (!File.Exists(backupIndexPath) || !File.Exists(backupMetaPath))
        {
            return false;
        }

        GgpkBackupMetadata? meta = LoadBackupMetadata(backupMetaPath);
        if (meta == null || string.IsNullOrEmpty(meta.LastPatchedIndexSha256))
        {
            return false;
        }

        string currentSha = target.IsLooseBundles2
            ? ComputeSha256Hex(File.ReadAllBytes(target.IndexFilePath!))
            : ReadCurrentIndexContentSha256ReadOnly(target.GgpkPath!);

        if (!string.Equals(currentSha, meta.LastPatchedIndexSha256, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!skipProcessCheck)
        {
            EnsureGameNotRunning();
        }

        Console.WriteLine("[预处理] 检测到当前客户端已应用旧版补丁，先自动还原至纯净原版快照后再提取构建...");
        RestoreOriginalCore(targetPath, skipProcessCheck);
        return true;
    }

    public static int ApplyPatchZip(string targetPath, string patchZipPath)
        => ApplyPatchZipCore(targetPath, patchZipPath, skipProcessCheck: false);

    internal static int ApplyPatchZipCore(string targetPath, string patchZipPath, bool skipProcessCheck)
    {
        if (!skipProcessCheck)
        {
            EnsureGameNotRunning();
        }

        if (!File.Exists(patchZipPath))
        {
            throw new FileNotFoundException($"未找到补丁包: {patchZipPath}", patchZipPath);
        }

        if (CnDataSource.ClassifyZip(patchZipPath) == PackZipKind.CnSourcePack)
        {
            throw new InvalidDataException(
                $"该 ZIP 是国服汉化包（{Path.GetFileName(patchZipPath)}），需先与当前国际服合并，请使用菜单 [2] 导入汉化包。");
        }

        ClientTarget target = ClientTarget.Resolve(targetPath);
        if (target.IsLooseBundles2)
        {
            return ApplyToLooseBundles2(target, patchZipPath, skipProcessCheck);
        }

        return ApplyToStandaloneGgpk(target.GgpkPath!, patchZipPath, skipProcessCheck);
    }

    private static int ApplyToStandaloneGgpk(string ggpkPath, string patchZipPath, bool skipProcessCheck)
    {
        if (!File.Exists(ggpkPath))
        {
            throw new FileNotFoundException($"未找到 Content.ggpk: {ggpkPath}", ggpkPath);
        }

        string backupDir = GetBackupDirectory(ggpkPath);
        Directory.CreateDirectory(backupDir);
        string backupIndexPath = Path.Combine(backupDir, OriginalIndexFileName);
        string backupMetaPath = Path.Combine(backupDir, BackupMetaFileName);

        GgpkBackupMetadata? existingMeta = LoadBackupMetadata(backupMetaPath);

        if (existingMeta != null && !string.IsNullOrEmpty(existingMeta.LastPatchedIndexSha256) && File.Exists(backupIndexPath))
        {
            string curActualSha = ReadCurrentIndexContentSha256ReadOnly(ggpkPath);
            if (string.Equals(curActualSha, existingMeta.LastPatchedIndexSha256, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("[预处理] 检测到当前 GGPK 已应用旧版补丁，先自动还原至纯净原版快照后再写入新补丁...");
                RestoreOriginalCore(ggpkPath, skipProcessCheck);
                existingMeta = LoadBackupMetadata(backupMetaPath);
            }
            else if (existingMeta.HostBundleBackups.Count > 0)
            {
                RestoreStaleHostBundlesIfNeeded(ggpkPath, backupDir, existingMeta);
            }
        }

        List<(string NormalizedPath, byte[] Data)> zipPayloads = ReadZipPayloads(patchZipPath);
        if (zipPayloads.Count == 0)
        {
            throw new InvalidOperationException($"补丁 ZIP 为空: {patchZipPath}");
        }

        Console.WriteLine($"[注入] 正在打开 Content.ggpk (读写模式，引擎: {OodleCodec.ActiveEngineSummary}): {ggpkPath}");

        int replacedCount;
        string patchedIndexContentSha256;
        string origIndexHex;
        string origBundles2Hex;
        int origBundles2ChildCount;
        Vector256<byte> origIndexHash;
        Vector256<byte> origBundles2Hash;
        Dictionary<string, string> preservedSubDirs = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Vector256<byte>> preservedSubDirVectors = new(StringComparer.OrdinalIgnoreCase);
        List<HostBundleBackupEntry> usedHostBackups = [];
        (string Path, byte[] ExpectedBytes) verifySample;

        using (LibGGPK3.GGPK ggpk = new(ggpkPath))
        {
            DirectoryRecord bundles2Dir = GetBundles2Directory(ggpk);
            GgpkFileRecord ggpkIndexRecord = GetGgpkIndexFileRecord(bundles2Dir);

            if (bundles2Dir.TryFindNode("LibGGPK3", out TreeNode? legacyDir) && legacyDir != null)
            {
                Console.WriteLine("[清理] 移除旧版遗留的一级目录 Bundles2/LibGGPK3...");
                legacyDir.Remove();
            }

            byte[] currentIndexBytes = ggpkIndexRecord.Read();
            string currentIndexActualSha = ComputeSha256Hex(currentIndexBytes);
            origIndexHash = BytesToVector256(SHA256.HashData(currentIndexBytes));
            origIndexHex = Vector256ToHex(origIndexHash);
            origBundles2Hash = bundles2Dir.Hash;
            origBundles2Hex = Vector256ToHex(origBundles2Hash);
            origBundles2ChildCount = bundles2Dir.Count;

            ManagedBundleIndex index = ManagedBundleIndex.Load(currentIndexBytes, new GgpkBundleProvider(bundles2Dir));
            index.ParsePaths();

            bool backupMatchesCurrent = existingMeta != null
                && string.Equals(existingMeta.OriginalIndexSha256, currentIndexActualSha, StringComparison.OrdinalIgnoreCase)
                && File.Exists(backupIndexPath);

            if (backupMatchesCurrent)
            {
                Console.WriteLine("[备份] 当前原版 Bundles2/_.index.bin 与已有备份快照一致，直接复用原版备份。");
            }
            else
            {
                Console.WriteLine($"[备份] 正在备份当前官方原版 Bundles2/_.index.bin ({currentIndexBytes.Length / 1024.0 / 1024.0:F2} MB) -> {backupIndexPath}");
                File.WriteAllBytes(backupIndexPath, currentIndexBytes);
                existingMeta = new GgpkBackupMetadata
                {
                    CreatedAtUtc = DateTime.UtcNow.ToString("O"),
                    GgpkPath = Path.GetFullPath(ggpkPath),
                    OriginalIndexSha256 = currentIndexActualSha,
                    OriginalIndexSize = currentIndexBytes.Length
                };
            }

            List<(string Path, ManagedFileRecord Record, byte[] Data)> validItems = [];
            int skippedEntries = 0;
            foreach ((string path, byte[] data) in zipPayloads)
            {
                if (index.TryGetFile(path, out ManagedFileRecord? fileRec) && fileRec != null)
                {
                    validItems.Add((path, fileRec, data));
                }
                else
                {
                    skippedEntries++;
                }
            }

            if (validItems.Count == 0)
            {
                throw new InvalidOperationException("补丁 ZIP 中没有任何文件匹配当前 Content.ggpk 索引，已取消注入。");
            }

            verifySample = (validItems[0].Path, validItems[0].Data);

            List<ManagedBundleRecord> candidateHosts = SelectCandidateHostBundles(index, bundles2Dir);
            if (candidateHosts.Count == 0)
            {
                throw new InvalidOperationException("未能在 Content.ggpk 的 Bundles2 二级子目录中找到可用的官方宿主 Bundle。");
            }

            List<(ManagedBundleRecord Host, List<(string Path, ManagedFileRecord Record, byte[] Data)> Items)> hostAssignments =
                AssignItemsToHostBundles(validItems, candidateHosts);

            foreach ((ManagedBundleRecord host, _) in hostAssignments)
            {
                string subDirName = GetTopSubDirectoryName(host.Path);
                if (!preservedSubDirVectors.ContainsKey(subDirName))
                {
                    if (!bundles2Dir.TryFindNode(subDirName, out TreeNode? subNode) || subNode is not DirectoryRecord subDir)
                    {
                        throw new InvalidDataException($"无法在 GGPK 中定位二级目录 Bundles2/{subDirName}。");
                    }
                    preservedSubDirs[subDirName] = Vector256ToHex(subDir.Hash);
                    preservedSubDirVectors[subDirName] = subDir.Hash;
                }
            }

            Console.WriteLine(
                $"[注入] 准备写入 {validItems.Count} 个汉化文件 (跳过非匹配条目 {skippedEntries} 个)，复用 {hostAssignments.Count} 个官方二级目录宿主 Bundle...");

            List<(ManagedFileRecord FileRec, ManagedBundleRecord HostRec, int Offset, int Size)> pendingRedirects = [];
            int hostIdx = 0;

            foreach ((ManagedBundleRecord hostRec, var items) in hostAssignments)
            {
                string relPath = hostRec.Path.Replace('\\', '/').TrimStart('/');
                if (!bundles2Dir.TryFindNode(relPath, out TreeNode? hostNode) || hostNode is not GgpkFileRecord hostFileRecord)
                {
                    throw new InvalidDataException($"无法在 GGPK 中定位宿主 Bundle 文件: Bundles2/{relPath}");
                }

                byte[] origHostCompressed = hostFileRecord.Read();
                string origHostSha = ComputeSha256Hex(origHostCompressed);
                string hostBakFileName = $"host_{hostIdx++}.bundle.bin";
                string hostBakPath = Path.Combine(backupDir, hostBakFileName);

                HostBundleBackupEntry? existingHostBak = existingMeta?.HostBundleBackups.FirstOrDefault(h =>
                    string.Equals(h.RelativePath, relPath, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(h.OriginalSha256, origHostSha, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(Path.Combine(backupDir, h.BackupFileName)));

                if (existingHostBak != null)
                {
                    hostBakFileName = existingHostBak.BackupFileName;
                }
                else
                {
                    File.WriteAllBytes(hostBakPath, origHostCompressed);
                    Console.WriteLine($"[备份] 已备份宿主 Bundle: Bundles2/{relPath} ({origHostCompressed.Length / 1024.0:F1} KB) -> {hostBakFileName}");
                }

                byte[] origUncompressed = BundleCodec.DecompressAll(origHostCompressed);
                long totalNewSize = origUncompressed.Length + items.Sum(x => (long)x.Data.Length);
                if (totalNewSize > int.MaxValue)
                {
                    throw new InvalidOperationException($"宿主 Bundle 未压缩体积超出限制: {totalNewSize}");
                }

                using MemoryStream merged = new((int)totalNewSize);
                merged.Write(origUncompressed, 0, origUncompressed.Length);

                foreach ((_, ManagedFileRecord fileRec, byte[] data) in items)
                {
                    int offset = (int)merged.Position;
                    merged.Write(data, 0, data.Length);
                    pendingRedirects.Add((fileRec, hostRec, offset, data.Length));
                }

                byte[] patchedHostCompressed = BundleCodec.Compress(merged.GetBuffer().AsSpan(0, (int)merged.Length));
                hostFileRecord.Write(patchedHostCompressed);
                hostRec.UncompressedSize = (int)merged.Length;

                string patchedHostSha = ComputeSha256Hex(patchedHostCompressed);
                usedHostBackups.Add(new HostBundleBackupEntry
                {
                    RelativePath = relPath,
                    BackupFileName = hostBakFileName,
                    OriginalSha256 = origHostSha,
                    OriginalSize = origHostCompressed.Length,
                    LastPatchedSha256 = patchedHostSha
                });
            }

            foreach ((ManagedFileRecord fileRec, ManagedBundleRecord hostRec, int offset, int size) in pendingRedirects)
            {
                fileRec.Redirect(hostRec, offset, size);
            }

            replacedCount = pendingRedirects.Count;
            byte[] patchedIndexBytes = index.SerializeAndCompress();
            patchedIndexContentSha256 = ComputeSha256Hex(patchedIndexBytes);
            ggpkIndexRecord.Write(patchedIndexBytes, origIndexHash);
            Console.WriteLine($"[防覆写] 已保持 Bundles2/_.index.bin 原版校验哈希 ({origIndexHex[..12]}...)，实际新索引内容已写入 ({patchedIndexBytes.Length / 1024.0 / 1024.0:F2} MB)");
        }

        using (LibGGPK3.GGPK hashGgpk = new(ggpkPath))
        {
            DirectoryRecord bundles2Dir = GetBundles2Directory(hashGgpk);

            foreach ((string subDirName, Vector256<byte> origSubHash) in preservedSubDirVectors)
            {
                if (bundles2Dir.TryFindNode(subDirName, out TreeNode? subNode) && subNode is DirectoryRecord subDir)
                {
                    if (subDir.Hash != origSubHash)
                    {
                        WriteDirectoryHashChecked(hashGgpk, subDir, origSubHash);
                    }
                    Console.WriteLine($"[防覆写] 已保持二级目录 Bundles2/{subDirName} 原版校验哈希 ({Vector256ToHex(origSubHash)[..12]}...)");
                }
            }

            if (bundles2Dir.Hash != origBundles2Hash)
            {
                WriteDirectoryHashChecked(hashGgpk, bundles2Dir, origBundles2Hash);
            }
        }

        existingMeta!.LastPatchedAtUtc = DateTime.UtcNow.ToString("O");
        existingMeta.LastPatchedIndexSha256 = patchedIndexContentSha256;
        existingMeta.LastPatchZipPath = Path.GetFullPath(patchZipPath);
        existingMeta.CreatedCustomBundles.Clear();
        existingMeta.HostBundleBackups = usedHostBackups;
        existingMeta.PreservedSubDirHashes = preservedSubDirs;
        File.WriteAllText(backupMetaPath, JsonSerializer.Serialize(existingMeta, PrettyJson), Encoding.UTF8);

        VerifyPatchedGgpkReadOnly(
            ggpkPath,
            origBundles2ChildCount,
            origBundles2Hex,
            origIndexHex,
            patchedIndexContentSha256,
            preservedSubDirs,
            verifySample.Path,
            verifySample.ExpectedBytes);

        Console.WriteLine($"[完成] 注入并回读自检全部通过！已替换 {replacedCount} 个汉化文件（未向 Bundles2 一级目录新增任何文件/文件夹）。");
        Console.WriteLine("[提示] 请正常启动游戏，在登录界面右上角或 设置 -> 界面 -> 语言 中选择「繁體中文」即可显示简体中文与所选字体。");
        return replacedCount;
    }

    public static void RestoreOriginal(string targetPath)
        => RestoreOriginalCore(targetPath, skipProcessCheck: false);

    internal static void RestoreOriginalCore(string targetPath, bool skipProcessCheck)
    {
        if (!skipProcessCheck)
        {
            EnsureGameNotRunning();
        }

        ClientTarget target = ClientTarget.Resolve(targetPath);
        if (target.IsLooseBundles2)
        {
            RestoreLooseBundles2(target);
            return;
        }

        RestoreStandaloneGgpk(target.GgpkPath!);
    }

    private static void RestoreStandaloneGgpk(string ggpkPath)
    {
        if (!File.Exists(ggpkPath))
        {
            throw new FileNotFoundException($"未找到 Content.ggpk: {ggpkPath}", ggpkPath);
        }

        string backupDir = GetBackupDirectory(ggpkPath);
        string backupIndexPath = Path.Combine(backupDir, OriginalIndexFileName);
        string backupMetaPath = Path.Combine(backupDir, BackupMetaFileName);

        if (!File.Exists(backupIndexPath))
        {
            throw new FileNotFoundException(
                $"未找到原版索引备份文件: {backupIndexPath}。若需官方彻底修复，请运行游戏目录下的 PackCheck.exe。",
                backupIndexPath);
        }

        GgpkBackupMetadata? meta = LoadBackupMetadata(backupMetaPath);

        byte[] originalIndexBytes = File.ReadAllBytes(backupIndexPath);
        string backupSha = ComputeSha256Hex(originalIndexBytes);
        if (meta != null && !string.Equals(meta.OriginalIndexSha256, backupSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("备份文件 original_index.bin 哈希校验失败，已中止还原以保护客户端！");
        }

        string currentIndexSha = ReadCurrentIndexContentSha256ReadOnly(ggpkPath);
        if (meta != null)
        {
            bool matchesLastPatched = !string.IsNullOrEmpty(meta.LastPatchedIndexSha256)
                && string.Equals(currentIndexSha, meta.LastPatchedIndexSha256, StringComparison.OrdinalIgnoreCase);
            bool matchesOriginal = string.Equals(currentIndexSha, meta.OriginalIndexSha256, StringComparison.OrdinalIgnoreCase);

            if (!matchesLastPatched && !matchesOriginal)
            {
                if (meta.HostBundleBackups.Count > 0)
                {
                    RestoreStaleHostBundlesIfNeeded(ggpkPath, backupDir, meta);
                    File.WriteAllText(backupMetaPath, JsonSerializer.Serialize(meta, PrettyJson), Encoding.UTF8);
                }

                throw new InvalidOperationException(
                    "检测到当前 Content.ggpk 与上次汉化记录不一致（游戏可能已官方更新或被其他工具修改）。" +
                    "为避免旧版备份覆盖新版客户端导致报错（如 Data file too small），已中止还原。\n" +
                    "请删除游戏目录下的 Poe2CnPatcher.bak 文件夹并运行 PackCheck.exe（或启动官方启动器修复）恢复纯净原版。");
            }

            if (matchesOriginal && string.IsNullOrEmpty(meta.LastPatchedIndexSha256))
            {
                Console.WriteLine("[完成] 当前 Content.ggpk 已是官方原版，无需重复还原。");
                return;
            }
        }

        Console.WriteLine("[还原] 正在打开 Content.ggpk 并恢复官方原版索引与宿主 Bundle ...");

        using (LibGGPK3.GGPK ggpk = new(ggpkPath))
        {
            DirectoryRecord bundles2Dir = GetBundles2Directory(ggpk);
            GgpkFileRecord idxFile = GetGgpkIndexFileRecord(bundles2Dir);

            idxFile.Write(originalIndexBytes);

            int restoredHosts = 0;
            HashSet<string> subDirsToRenew = new(StringComparer.OrdinalIgnoreCase);

            if (meta != null)
            {
                foreach (HostBundleBackupEntry hostBak in meta.HostBundleBackups)
                {
                    string hostBakPath = Path.Combine(backupDir, hostBak.BackupFileName);
                    if (!File.Exists(hostBakPath))
                    {
                        Console.WriteLine($"[警告] 未找到宿主 Bundle 备份文件 {hostBak.BackupFileName}，跳过恢复 Bundles2/{hostBak.RelativePath}。");
                        continue;
                    }

                    byte[] origHostBytes = File.ReadAllBytes(hostBakPath);
                    string actualBakSha = ComputeSha256Hex(origHostBytes);
                    if (!string.Equals(actualBakSha, hostBak.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"宿主备份文件 {hostBak.BackupFileName} 哈希校验失败，已中止还原！");
                    }

                    string cleanRel = hostBak.RelativePath.Replace('\\', '/').TrimStart('/');
                    if (bundles2Dir.TryFindNode(cleanRel, out TreeNode? hostNode) && hostNode is GgpkFileRecord hostFile)
                    {
                        hostFile.Write(origHostBytes);
                        restoredHosts++;
                        subDirsToRenew.Add(GetTopSubDirectoryName(cleanRel));
                    }
                }

                int removedLegacy = 0;
                foreach (string relBundlePath in meta.CreatedCustomBundles)
                {
                    string cleanRel = relBundlePath.Replace('\\', '/').TrimStart('/');
                    if (bundles2Dir.TryFindNode(cleanRel, out TreeNode? customNode) && customNode != null)
                    {
                        customNode.Remove();
                        removedLegacy++;
                    }
                }

                if (bundles2Dir.TryFindNode("LibGGPK3", out TreeNode? legacyDir) && legacyDir != null)
                {
                    legacyDir.Remove();
                    removedLegacy++;
                }

                foreach (string key in meta.PreservedSubDirHashes.Keys)
                {
                    subDirsToRenew.Add(key);
                }

                ggpk.RenewHashes(forceRenewRoot: false);
                foreach (string subName in subDirsToRenew)
                {
                    if (bundles2Dir.TryFindNode(subName, out TreeNode? sn) && sn is DirectoryRecord sd)
                    {
                        Vector256<byte> realHash = ComputeDirectoryHash(sd);
                        if (sd.Hash != realHash)
                        {
                            WriteDirectoryHashChecked(ggpk, sd, realHash);
                        }
                    }
                }

                Console.WriteLine($"[完成] 已无损还原官方原版 _.index.bin、恢复 {restoredHosts} 个宿主 Bundle，清理 {removedLegacy} 个旧版残留节点！");
            }
            else
            {
                ggpk.RenewHashes(forceRenewRoot: false);
                Console.WriteLine("[完成] 已成功还原官方原版 _.index.bin！");
            }
        }

        if (meta != null)
        {
            meta.LastPatchedIndexSha256 = null;
            meta.CreatedCustomBundles.Clear();
            foreach (HostBundleBackupEntry hb in meta.HostBundleBackups)
            {
                hb.LastPatchedSha256 = null;
            }
            File.WriteAllText(backupMetaPath, JsonSerializer.Serialize(meta, PrettyJson), Encoding.UTF8);
        }
    }

    private static int ApplyToLooseBundles2(ClientTarget target, string patchZipPath, bool skipProcessCheck)
    {
        string bundles2Dir = target.Bundles2Dir!;
        string indexFilePath = target.IndexFilePath!;
        string backupDir = Path.Combine(target.GameRootDir, BackupFolderName);
        Directory.CreateDirectory(backupDir);
        string backupIndexPath = Path.Combine(backupDir, OriginalIndexFileName);
        string backupMetaPath = Path.Combine(backupDir, BackupMetaFileName);

        GgpkBackupMetadata? existingMeta = LoadBackupMetadata(backupMetaPath);

        if (existingMeta != null && !string.IsNullOrEmpty(existingMeta.LastPatchedIndexSha256) && File.Exists(backupIndexPath))
        {
            string curActualSha = ComputeSha256Hex(File.ReadAllBytes(indexFilePath));
            if (string.Equals(curActualSha, existingMeta.LastPatchedIndexSha256, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("[预处理] 检测到当前 Bundles2 散包已应用旧版补丁，先自动还原至纯净原版快照后再写入新补丁...");
                RestoreLooseBundles2(target);
                existingMeta = LoadBackupMetadata(backupMetaPath);
            }
            else if (existingMeta.HostBundleBackups.Count > 0)
            {
                RestoreStaleLooseHostBundlesIfNeeded(bundles2Dir, backupDir, existingMeta);
            }
        }

        List<(string NormalizedPath, byte[] Data)> zipPayloads = ReadZipPayloads(patchZipPath);
        if (zipPayloads.Count == 0)
        {
            throw new InvalidOperationException($"补丁 ZIP 为空: {patchZipPath}");
        }

        Console.WriteLine($"[注入] 正在读取 Steam / Epic 散包目录（引擎: {OodleCodec.ActiveEngineSummary}）: {bundles2Dir}");

        byte[] currentIndexBytes = File.ReadAllBytes(indexFilePath);
        string currentIndexActualSha = ComputeSha256Hex(currentIndexBytes);

        bool backupMatchesCurrent = existingMeta != null
            && string.Equals(existingMeta.OriginalIndexSha256, currentIndexActualSha, StringComparison.OrdinalIgnoreCase)
            && File.Exists(backupIndexPath);

        if (backupMatchesCurrent)
        {
            Console.WriteLine("[备份] 当前原版 Bundles2\\_.index.bin 与已有备份快照一致，直接复用原版备份。");
        }
        else
        {
            Console.WriteLine($"[备份] 正在备份当前官方原版 Bundles2\\_.index.bin ({currentIndexBytes.Length / 1024.0 / 1024.0:F2} MB) -> {backupIndexPath}");
            File.WriteAllBytes(backupIndexPath, currentIndexBytes);
            existingMeta = new GgpkBackupMetadata
            {
                CreatedAtUtc = DateTime.UtcNow.ToString("O"),
                ClientKind = "LooseBundles2",
                GgpkPath = target.DisplayPath,
                OriginalIndexSha256 = currentIndexActualSha,
                OriginalIndexSize = currentIndexBytes.Length
            };
        }

        int replacedCount;
        byte[] patchedIndexBytes;
        string patchedIndexContentSha256;
        List<HostBundleBackupEntry> usedHostBackups = [];
        List<(string DiskPath, byte[] CompressedBytes)> pendingHostWrites = [];
        (string Path, byte[] ExpectedBytes) verifySample;

        ManagedBundleIndex index = ManagedBundleIndex.Load(currentIndexBytes, new DirectoryBundleProvider(bundles2Dir));
        index.ParsePaths();

        List<(string Path, ManagedFileRecord Record, byte[] Data)> validItems = [];
        int skippedEntries = 0;
        foreach ((string path, byte[] data) in zipPayloads)
        {
            if (index.TryGetFile(path, out ManagedFileRecord? fileRec) && fileRec != null)
            {
                validItems.Add((path, fileRec, data));
            }
            else
            {
                skippedEntries++;
            }
        }

        if (validItems.Count == 0)
        {
            throw new InvalidOperationException("补丁 ZIP 中没有任何文件匹配当前 Bundles2\\_.index.bin 索引，已取消注入。");
        }

        verifySample = (validItems[0].Path, validItems[0].Data);

        List<ManagedBundleRecord> candidateHosts = SelectCandidateHostBundlesForLoose(index, bundles2Dir);
        if (candidateHosts.Count == 0)
        {
            throw new InvalidOperationException("未能在 Bundles2 目录中找到可用的官方宿主 Bundle 文件。");
        }

        List<(ManagedBundleRecord Host, List<(string Path, ManagedFileRecord Record, byte[] Data)> Items)> hostAssignments =
            AssignItemsToHostBundles(validItems, candidateHosts);

        Console.WriteLine(
            $"[注入] 准备写入 {validItems.Count} 个汉化文件 (跳过非匹配条目 {skippedEntries} 个)，复用 {hostAssignments.Count} 个官方宿主 Bundle...");

        List<(ManagedFileRecord FileRec, ManagedBundleRecord HostRec, int Offset, int Size)> pendingRedirects = [];
        int hostIdx = 0;

        foreach ((ManagedBundleRecord hostRec, var items) in hostAssignments)
        {
            string relPath = hostRec.Path.Replace('\\', '/').TrimStart('/');
            string hostDiskPath = ResolveLooseBundleDiskPath(bundles2Dir, relPath);

            byte[] origHostCompressed = File.ReadAllBytes(hostDiskPath);
            string origHostSha = ComputeSha256Hex(origHostCompressed);
            string hostBakFileName = $"host_{hostIdx++}.bundle.bin";
            string hostBakPath = Path.Combine(backupDir, hostBakFileName);

            HostBundleBackupEntry? existingHostBak = existingMeta?.HostBundleBackups.FirstOrDefault(h =>
                string.Equals(h.RelativePath, relPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(h.OriginalSha256, origHostSha, StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(backupDir, h.BackupFileName)));

            if (existingHostBak != null)
            {
                hostBakFileName = existingHostBak.BackupFileName;
            }
            else
            {
                File.WriteAllBytes(hostBakPath, origHostCompressed);
                Console.WriteLine($"[备份] 已备份宿主 Bundle: Bundles2/{relPath} ({origHostCompressed.Length / 1024.0:F1} KB) -> {hostBakFileName}");
            }

            byte[] origUncompressed = BundleCodec.DecompressAll(origHostCompressed);
            long totalNewSize = origUncompressed.Length + items.Sum(x => (long)x.Data.Length);
            if (totalNewSize > int.MaxValue)
            {
                throw new InvalidOperationException($"宿主 Bundle 未压缩体积超出限制: {totalNewSize}");
            }

            using MemoryStream merged = new((int)totalNewSize);
            merged.Write(origUncompressed, 0, origUncompressed.Length);

            foreach ((_, ManagedFileRecord fileRec, byte[] data) in items)
            {
                int offset = (int)merged.Position;
                merged.Write(data, 0, data.Length);
                pendingRedirects.Add((fileRec, hostRec, offset, data.Length));
            }

            byte[] patchedHostCompressed = BundleCodec.Compress(merged.GetBuffer().AsSpan(0, (int)merged.Length));
            hostRec.UncompressedSize = (int)merged.Length;
            pendingHostWrites.Add((hostDiskPath, patchedHostCompressed));

            usedHostBackups.Add(new HostBundleBackupEntry
            {
                RelativePath = relPath,
                BackupFileName = hostBakFileName,
                OriginalSha256 = origHostSha,
                OriginalSize = origHostCompressed.Length,
                LastPatchedSha256 = ComputeSha256Hex(patchedHostCompressed)
            });
        }

        foreach ((ManagedFileRecord fileRec, ManagedBundleRecord hostRec, int offset, int size) in pendingRedirects)
        {
            fileRec.Redirect(hostRec, offset, size);
        }

        replacedCount = pendingRedirects.Count;
        patchedIndexBytes = index.SerializeAndCompress();
        patchedIndexContentSha256 = ComputeSha256Hex(patchedIndexBytes);

        foreach ((string diskPath, byte[] compressedBytes) in pendingHostWrites)
        {
            WriteFileAtomically(diskPath, compressedBytes);
        }
        WriteFileAtomically(indexFilePath, patchedIndexBytes);

        existingMeta!.ClientKind = "LooseBundles2";
        existingMeta.GgpkPath = target.DisplayPath;
        existingMeta.LastPatchedAtUtc = DateTime.UtcNow.ToString("O");
        existingMeta.LastPatchedIndexSha256 = patchedIndexContentSha256;
        existingMeta.LastPatchZipPath = Path.GetFullPath(patchZipPath);
        existingMeta.CreatedCustomBundles.Clear();
        existingMeta.HostBundleBackups = usedHostBackups;
        existingMeta.PreservedSubDirHashes.Clear();
        File.WriteAllText(backupMetaPath, JsonSerializer.Serialize(existingMeta, PrettyJson), Encoding.UTF8);

        VerifyPatchedLooseBundlesReadOnly(
            target,
            patchedIndexContentSha256,
            verifySample.Path,
            verifySample.ExpectedBytes);

        Console.WriteLine($"[完成] 散包注入并回读自检全部通过！已替换 {replacedCount} 个汉化文件（未向 Bundles2 新增任何额外文件）。");
        Console.WriteLine("[提示] 请正常通过 Steam / Epic 启动游戏，在登录界面右上角或 设置 -> 界面 -> 语言 中选择「繁體中文」即可显示简体中文与所选字体。");
        return replacedCount;
    }

    private static void RestoreLooseBundles2(ClientTarget target)
    {
        string bundles2Dir = target.Bundles2Dir!;
        string indexFilePath = target.IndexFilePath!;
        string backupDir = Path.Combine(target.GameRootDir, BackupFolderName);
        string backupIndexPath = Path.Combine(backupDir, OriginalIndexFileName);
        string backupMetaPath = Path.Combine(backupDir, BackupMetaFileName);

        if (!File.Exists(backupIndexPath))
        {
            throw new FileNotFoundException(
                $"未找到原版索引备份文件: {backupIndexPath}。若需官方彻底修复，请在 Steam / Epic 客户端中执行「验证游戏文件完整性」。",
                backupIndexPath);
        }

        GgpkBackupMetadata? meta = LoadBackupMetadata(backupMetaPath);

        byte[] originalIndexBytes = File.ReadAllBytes(backupIndexPath);
        string backupSha = ComputeSha256Hex(originalIndexBytes);
        if (meta != null && !string.Equals(meta.OriginalIndexSha256, backupSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("备份文件 original_index.bin 哈希校验失败，已中止还原以保护客户端！");
        }

        string currentIndexSha = ComputeSha256Hex(File.ReadAllBytes(indexFilePath));
        if (meta != null)
        {
            bool matchesLastPatched = !string.IsNullOrEmpty(meta.LastPatchedIndexSha256)
                && string.Equals(currentIndexSha, meta.LastPatchedIndexSha256, StringComparison.OrdinalIgnoreCase);
            bool matchesOriginal = string.Equals(currentIndexSha, meta.OriginalIndexSha256, StringComparison.OrdinalIgnoreCase);

            if (!matchesLastPatched && !matchesOriginal)
            {
                if (meta.HostBundleBackups.Count > 0)
                {
                    RestoreStaleLooseHostBundlesIfNeeded(bundles2Dir, backupDir, meta);
                    File.WriteAllText(backupMetaPath, JsonSerializer.Serialize(meta, PrettyJson), Encoding.UTF8);
                }

                throw new InvalidOperationException(
                    "检测到当前 Bundles2\\_.index.bin 与上次汉化记录不一致（游戏可能已官方更新或被其他工具修改）。" +
                    "为避免旧版备份覆盖新版客户端导致报错（如 Data file too small），已中止还原。\n" +
                    "请删除游戏目录下的 Poe2CnPatcher.bak 文件夹，并在 Steam / Epic 客户端中执行「验证游戏文件完整性」恢复纯净原版。");
            }

            if (matchesOriginal && string.IsNullOrEmpty(meta.LastPatchedIndexSha256))
            {
                Console.WriteLine("[完成] 当前 Steam / Epic 散包已是官方原版，无需重复还原。");
                return;
            }
        }

        Console.WriteLine("[还原] 正在恢复 Steam / Epic 散包原版 _.index.bin 与宿主 Bundle ...");

        int restoredHosts = 0;
        if (meta != null)
        {
            foreach (HostBundleBackupEntry hostBak in meta.HostBundleBackups)
            {
                string hostBakPath = Path.Combine(backupDir, hostBak.BackupFileName);
                if (!File.Exists(hostBakPath))
                {
                    Console.WriteLine($"[警告] 未找到宿主 Bundle 备份文件 {hostBak.BackupFileName}，跳过恢复 Bundles2/{hostBak.RelativePath}。");
                    continue;
                }

                byte[] origHostBytes = File.ReadAllBytes(hostBakPath);
                string actualBakSha = ComputeSha256Hex(origHostBytes);
                if (!string.Equals(actualBakSha, hostBak.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"宿主备份文件 {hostBak.BackupFileName} 哈希校验失败，已中止还原！");
                }

                string hostDiskPath = ResolveLooseBundleDiskPath(bundles2Dir, hostBak.RelativePath);
                WriteFileAtomically(hostDiskPath, origHostBytes);
                restoredHosts++;
            }
        }

        WriteFileAtomically(indexFilePath, originalIndexBytes);

        if (meta != null)
        {
            meta.LastPatchedIndexSha256 = null;
            meta.CreatedCustomBundles.Clear();
            foreach (HostBundleBackupEntry hb in meta.HostBundleBackups)
            {
                hb.LastPatchedSha256 = null;
            }
            File.WriteAllText(backupMetaPath, JsonSerializer.Serialize(meta, PrettyJson), Encoding.UTF8);
        }

        Console.WriteLine($"[完成] 已无损还原官方原版 Bundles2\\_.index.bin，并恢复 {restoredHosts} 个宿主 Bundle！");
    }

    private static void RestoreStaleLooseHostBundlesIfNeeded(string bundles2Dir, string backupDir, GgpkBackupMetadata meta)
    {
        int recovered = 0;
        foreach (HostBundleBackupEntry hb in meta.HostBundleBackups)
        {
            if (string.IsNullOrEmpty(hb.LastPatchedSha256)) continue;
            string bakPath = Path.Combine(backupDir, hb.BackupFileName);
            if (!File.Exists(bakPath)) continue;

            string hostDiskPath;
            try
            {
                hostDiskPath = ResolveLooseBundleDiskPath(bundles2Dir, hb.RelativePath);
            }
            catch
            {
                continue;
            }

            if (!File.Exists(hostDiskPath)) continue;

            string curSha = ComputeSha256Hex(File.ReadAllBytes(hostDiskPath));
            if (!string.Equals(curSha, hb.LastPatchedSha256, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            byte[] origBytes = File.ReadAllBytes(bakPath);
            if (!string.Equals(ComputeSha256Hex(origBytes), hb.OriginalSha256, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            WriteFileAtomically(hostDiskPath, origBytes);
            hb.LastPatchedSha256 = null;
            recovered++;
        }

        if (recovered > 0)
        {
            Console.WriteLine($"[预处理] 检测到游戏已更新，已自动回收 {recovered} 个历史宿主 Bundle 残留的旧补丁数据。");
        }
    }

    private static void VerifyPatchedLooseBundlesReadOnly(
        ClientTarget target,
        string expectedIndexContentSha256,
        string sampleInternalPath,
        byte[] sampleExpectedBytes)
    {
        string actualIdxContentSha = ComputeSha256Hex(File.ReadAllBytes(target.IndexFilePath!));
        if (!string.Equals(actualIdxContentSha, expectedIndexContentSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("自检失败：磁盘 Bundles2\\_.index.bin 内容未匹配刚写入的新索引。");
        }

        using ClientIndexSession verifySession = target.OpenReadOnly();
        verifySession.Index.ParsePaths();

        if (!verifySession.Index.TryGetFile(sampleInternalPath, out ManagedFileRecord? sampleRec) || sampleRec == null)
        {
            throw new InvalidDataException($"自检失败：新索引中未找到抽样文件 {sampleInternalPath}。");
        }

        byte[] readBack = sampleRec.Read();
        if (!readBack.AsSpan().SequenceEqual(sampleExpectedBytes))
        {
            throw new InvalidDataException($"自检失败：抽样文件 {sampleInternalPath} 解压回读内容与补丁 ZIP 不一致。");
        }
    }

    private static List<ManagedBundleRecord> SelectCandidateHostBundlesForLoose(ManagedBundleIndex index, string bundles2Dir)
    {
        List<ManagedBundleRecord> preferredSubDir = [];
        List<ManagedBundleRecord> fallbackAny = [];

        foreach (ManagedBundleRecord br in index.Bundles)
        {
            string cleanPath = br.Path.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(cleanPath)) continue;
            if (cleanPath.StartsWith("LibGGPK3/", StringComparison.OrdinalIgnoreCase)) continue;
            if (br.UncompressedSize <= 0 || br.UncompressedSize >= MaxHostUncompressedBytes / 2) continue;

            string diskPath;
            try
            {
                diskPath = ResolveLooseBundleDiskPath(bundles2Dir, cleanPath);
            }
            catch
            {
                continue;
            }

            if (!File.Exists(diskPath)) continue;

            if (cleanPath.Contains('/'))
            {
                preferredSubDir.Add(br);
            }
            else
            {
                fallbackAny.Add(br);
            }
        }

        List<ManagedBundleRecord> pool = preferredSubDir.Count > 0 ? preferredSubDir : fallbackAny;
        return pool
            .OrderByDescending(b => string.Equals(b.Path.Replace('\\', '/').TrimStart('/'), PreferredHostBundlePath, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenByDescending(b => b.Path.Replace('\\', '/').TrimStart('/').StartsWith("Folders/", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(b => b.UncompressedSize)
            .ToList();
    }

    private static string ResolveLooseBundleDiskPath(string bundles2Dir, string relativePath)
    {
        string cleanRel = relativePath.Replace('\\', '/').TrimStart('/');
        string fullRoot = Path.GetFullPath(bundles2Dir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        string fullTarget = Path.GetFullPath(Path.Combine(bundles2Dir, cleanRel.Replace('/', Path.DirectorySeparatorChar)));
        if (!fullTarget.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"检测到非法 Bundle 相对路径: {relativePath}");
        }
        return fullTarget;
    }

    private static void WriteFileAtomically(string targetPath, byte[] bytes)
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = targetPath + ".poe2patch.tmp";
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
            }
            throw;
        }
    }

    private static void RestoreStaleHostBundlesIfNeeded(string ggpkPath, string backupDir, GgpkBackupMetadata meta)
    {
        List<HostBundleBackupEntry> staleHosts = [];

        using (FileStream fs = new(ggpkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (LibGGPK3.GGPK ggpk = new(fs, leaveOpen: false))
        {
            if (!ggpk.Root.TryFindNode("Bundles2", out TreeNode? b2Node) || b2Node is not DirectoryRecord b2Dir)
            {
                return;
            }

            foreach (HostBundleBackupEntry hb in meta.HostBundleBackups)
            {
                if (string.IsNullOrEmpty(hb.LastPatchedSha256)) continue;
                string bakPath = Path.Combine(backupDir, hb.BackupFileName);
                if (!File.Exists(bakPath)) continue;

                string cleanRel = hb.RelativePath.Replace('\\', '/').TrimStart('/');
                if (b2Dir.TryFindNode(cleanRel, out TreeNode? node) && node is GgpkFileRecord fileRec)
                {
                    string curSha = ComputeSha256Hex(fileRec.Read());
                    if (string.Equals(curSha, hb.LastPatchedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        staleHosts.Add(hb);
                    }
                }
            }
        }

        if (staleHosts.Count == 0) return;

        Console.WriteLine($"[预处理] 检测到游戏已更新，正在回收 {staleHosts.Count} 个历史宿主 Bundle 残留的旧补丁数据...");
        using LibGGPK3.GGPK rwGgpk = new(ggpkPath);
        DirectoryRecord bundles2Dir = GetBundles2Directory(rwGgpk);
        HashSet<string> subDirs = new(StringComparer.OrdinalIgnoreCase);

        foreach (HostBundleBackupEntry hb in staleHosts)
        {
            byte[] origBytes = File.ReadAllBytes(Path.Combine(backupDir, hb.BackupFileName));
            if (!string.Equals(ComputeSha256Hex(origBytes), hb.OriginalSha256, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string cleanRel = hb.RelativePath.Replace('\\', '/').TrimStart('/');
            if (bundles2Dir.TryFindNode(cleanRel, out TreeNode? node) && node is GgpkFileRecord fileRec)
            {
                fileRec.Write(origBytes);
                subDirs.Add(GetTopSubDirectoryName(cleanRel));
                hb.LastPatchedSha256 = null;
            }
        }

        rwGgpk.RenewHashes(forceRenewRoot: false);
        foreach (string subName in subDirs)
        {
            if (bundles2Dir.TryFindNode(subName, out TreeNode? sn) && sn is DirectoryRecord sd)
            {
                Vector256<byte> realHash = ComputeDirectoryHash(sd);
                if (sd.Hash != realHash)
                {
                    WriteDirectoryHashChecked(rwGgpk, sd, realHash);
                }
            }
        }
    }

    private static void VerifyPatchedGgpkReadOnly(
        string ggpkPath,
        int expectedBundles2Count,
        string expectedBundles2Hash,
        string expectedIndexRecordHash,
        string expectedIndexContentSha256,
        Dictionary<string, string> expectedSubDirHashes,
        string sampleInternalPath,
        byte[] sampleExpectedBytes)
    {
        using FileStream fs = new(ggpkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using LibGGPK3.GGPK verifyGgpk = new(fs, leaveOpen: false);

        DirectoryRecord b2 = GetBundles2Directory(verifyGgpk);
        if (b2.Count != expectedBundles2Count)
        {
            throw new InvalidDataException($"自检失败：Bundles2 一级条目数异常 (期望 {expectedBundles2Count}，实际 {b2.Count})。");
        }

        string actualB2Hash = Vector256ToHex(b2.Hash);
        if (!string.Equals(actualB2Hash, expectedBundles2Hash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"自检失败：Bundles2 目录哈希偏离原版 (期望 {expectedBundles2Hash}，实际 {actualB2Hash})。");
        }

        foreach ((string subName, string expectedSubHash) in expectedSubDirHashes)
        {
            if (!b2.TryFindNode(subName, out TreeNode? sn) || sn is not DirectoryRecord sd)
            {
                throw new InvalidDataException($"自检失败：未找到二级目录 Bundles2/{subName}。");
            }
            string actualSubHash = Vector256ToHex(sd.Hash);
            if (!string.Equals(actualSubHash, expectedSubHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"自检失败：Bundles2/{subName} 目录哈希偏离原版 (期望 {expectedSubHash}，实际 {actualSubHash})。");
            }
        }

        GgpkFileRecord idxFile = GetGgpkIndexFileRecord(b2);
        string actualIdxRecordHash = Vector256ToHex(idxFile.Hash);
        if (!string.Equals(actualIdxRecordHash, expectedIndexRecordHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"自检失败：_.index.bin 头部校验哈希偏离原版 (期望 {expectedIndexRecordHash}，实际 {actualIdxRecordHash})。");
        }

        byte[] idxRawBytes = idxFile.Read();
        string actualIdxContentSha = ComputeSha256Hex(idxRawBytes);
        if (!string.Equals(actualIdxContentSha, expectedIndexContentSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("自检失败：_.index.bin 实际内容未匹配刚写入的新索引。");
        }

        ManagedBundleIndex verifyIndex = ManagedBundleIndex.Load(idxRawBytes, new GgpkBundleProvider(b2));
        verifyIndex.ParsePaths();

        if (!verifyIndex.TryGetFile(sampleInternalPath, out ManagedFileRecord? sampleRec) || sampleRec == null)
        {
            throw new InvalidDataException($"自检失败：新索引中未找到抽样文件 {sampleInternalPath}。");
        }

        byte[] readBack = sampleRec.Read();
        if (!readBack.AsSpan().SequenceEqual(sampleExpectedBytes))
        {
            throw new InvalidDataException($"自检失败：抽样文件 {sampleInternalPath} 解压回读内容与补丁 ZIP 不一致。");
        }
    }

    private static List<(string NormalizedPath, byte[] Data)> ReadZipPayloads(string patchZipPath)
    {
        List<(string NormalizedPath, byte[] Data)> result = [];
        using ZipArchive zip = ZipFile.OpenRead(patchZipPath);
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            if (entry.Length == 0 || string.IsNullOrEmpty(entry.Name)) continue;
            string normalized = entry.FullName.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
            using Stream s = entry.Open();
            using MemoryStream ms = new((int)entry.Length);
            s.CopyTo(ms);
            result.Add((normalized, ms.ToArray()));
        }
        return result;
    }

    private static List<ManagedBundleRecord> SelectCandidateHostBundles(ManagedBundleIndex index, DirectoryRecord bundles2Dir)
    {
        List<ManagedBundleRecord> candidates = [];
        foreach (ManagedBundleRecord br in index.Bundles)
        {
            string cleanPath = br.Path.Replace('\\', '/').TrimStart('/');
            if (!cleanPath.Contains('/')) continue;
            if (cleanPath.StartsWith("LibGGPK3/", StringComparison.OrdinalIgnoreCase)) continue;
            if (br.UncompressedSize <= 0 || br.UncompressedSize >= MaxHostUncompressedBytes / 2) continue;

            if (bundles2Dir.TryFindNode(cleanPath, out TreeNode? node) && node is GgpkFileRecord)
            {
                candidates.Add(br);
            }
        }

        return candidates
            .OrderByDescending(b => string.Equals(b.Path.Replace('\\', '/').TrimStart('/'), PreferredHostBundlePath, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenByDescending(b => b.Path.Replace('\\', '/').TrimStart('/').StartsWith("Folders/", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(b => b.UncompressedSize)
            .ToList();
    }

    private static List<(ManagedBundleRecord Host, List<(string Path, ManagedFileRecord Record, byte[] Data)> Items)> AssignItemsToHostBundles(
        List<(string Path, ManagedFileRecord Record, byte[] Data)> validItems,
        List<ManagedBundleRecord> candidateHosts)
    {
        List<(ManagedBundleRecord Host, List<(string Path, ManagedFileRecord Record, byte[] Data)> Items)> assignments = [];
        int hostCursor = 0;

        ManagedBundleRecord currentHost = candidateHosts[hostCursor++];
        long currentSize = currentHost.UncompressedSize;
        List<(string Path, ManagedFileRecord Record, byte[] Data)> currentBucket = [];

        foreach (var item in validItems)
        {
            if (currentBucket.Count > 0 && currentSize + item.Data.Length > MaxHostUncompressedBytes)
            {
                assignments.Add((currentHost, currentBucket));
                if (hostCursor >= candidateHosts.Count)
                {
                    throw new InvalidOperationException("补丁未压缩总体积过大，可用的二级目录宿主 Bundle 数量不足。");
                }
                currentHost = candidateHosts[hostCursor++];
                currentSize = currentHost.UncompressedSize;
                currentBucket = [];
            }

            currentBucket.Add(item);
            currentSize += item.Data.Length;
        }

        if (currentBucket.Count > 0)
        {
            assignments.Add((currentHost, currentBucket));
        }

        return assignments;
    }

    private static string GetTopSubDirectoryName(string relativePathUnderBundles2)
    {
        string clean = relativePathUnderBundles2.Replace('\\', '/').TrimStart('/');
        int slash = clean.IndexOf('/');
        if (slash <= 0)
        {
            throw new InvalidDataException($"宿主 Bundle 路径必须位于 Bundles2 二级子目录下: {relativePathUnderBundles2}");
        }
        return clean[..slash];
    }

    private static GgpkBackupMetadata? LoadBackupMetadata(string backupMetaPath)
    {
        return File.Exists(backupMetaPath)
            ? JsonSerializer.Deserialize<GgpkBackupMetadata>(File.ReadAllText(backupMetaPath, Encoding.UTF8))
            : null;
    }

    private static string ReadCurrentIndexContentSha256ReadOnly(string ggpkPath)
    {
        using FileStream fs = new(ggpkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using LibGGPK3.GGPK ggpk = new(fs, leaveOpen: false);
        if (!ggpk.Root.TryFindNode("Bundles2/_.index.bin", out TreeNode? node) || node is not GgpkFileRecord file)
        {
            return string.Empty;
        }
        return ComputeSha256Hex(file.Read());
    }

    private static DirectoryRecord GetBundles2Directory(LibGGPK3.GGPK ggpk)
    {
        if (!ggpk.Root.TryFindNode("Bundles2", out TreeNode? node) || node is not DirectoryRecord dir)
        {
            throw new InvalidDataException("无法在 Content.ggpk 中定位 Bundles2 目录。");
        }
        return dir;
    }

    private static GgpkFileRecord GetGgpkIndexFileRecord(DirectoryRecord bundles2Dir)
    {
        if (!bundles2Dir.TryFindNode("_.index.bin", out TreeNode? node) || node is not GgpkFileRecord file)
        {
            throw new InvalidDataException("无法在 Content.ggpk 中定位 Bundles2/_.index.bin。");
        }
        return file;
    }

    private static string GetBackupDirectory(string ggpkPath)
    {
        string gameDir = Path.GetDirectoryName(Path.GetFullPath(ggpkPath)) ?? Environment.CurrentDirectory;
        return Path.Combine(gameDir, BackupFolderName);
    }

    private static string ComputeSha256Hex(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data));

    private static Vector256<byte> ComputeDirectoryHash(DirectoryRecord dir)
    {
        using MemoryStream ms = new(dir.Count * 32);
        byte[] buf = new byte[32];
        foreach (TreeNode child in dir)
        {
            child.Hash.CopyTo(buf);
            ms.Write(buf, 0, 32);
        }
        return BytesToVector256(SHA256.HashData(ms.GetBuffer().AsSpan(0, (int)ms.Length)));
    }

    private static void WriteDirectoryHashChecked(LibGGPK3.GGPK ggpk, DirectoryRecord dir, Vector256<byte> targetHash)
    {
        Stream s = ggpk.UnsafeGetStream();
        Span<byte> tag = stackalloc byte[4];
        s.Position = dir.Offset + 4;
        s.ReadExactly(tag);
        if (!tag.SequenceEqual("PDIR"u8))
        {
            throw new InvalidDataException($"目录记录魔数校验失败 (Offset={dir.Offset})，已中止哈希写入以保护 GGPK。");
        }

        Span<byte> curOnDisk = stackalloc byte[32];
        s.Position = dir.Offset + 16;
        s.ReadExactly(curOnDisk);
        Span<byte> expectedInMem = stackalloc byte[32];
        dir.Hash.CopyTo(expectedInMem);
        if (!curOnDisk.SequenceEqual(expectedInMem))
        {
            throw new InvalidDataException($"目录 {dir.Name} 磁盘哈希与内存节点状态不一致，已中止写入以保护 GGPK。");
        }

        Span<byte> targetBytes = stackalloc byte[32];
        targetHash.CopyTo(targetBytes);
        s.Position = dir.Offset + 16;
        s.Write(targetBytes);
        s.Flush();
    }

    private static Vector256<byte> BytesToVector256(ReadOnlySpan<byte> hashBytes)
        => Vector256.Create(hashBytes);

    private static string Vector256ToHex(Vector256<byte> hash)
    {
        Span<byte> buf = stackalloc byte[32];
        hash.CopyTo(buf);
        return Convert.ToHexString(buf);
    }
}
