using System.IO.Compression;
using LibGGPK3;
using LibGGPK3.Records;
using Poe2CnPatcher.Core.Bundles;
using GgpkFileRecord = LibGGPK3.Records.FileRecord;

namespace Poe2CnPatcher.Core.Source;

public enum PackZipKind
{
    Unknown,
    CnSourcePack,
    BuiltPatch,
    CsdOnly
}

public sealed class CnDataSource
{
    public const string DefaultSourcePackFileName = "poe2-cn-source-pack.zip";

    public static PackZipKind ClassifyZip(string zipPath)
    {
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(zipPath);
            bool hasSc = false;
            bool hasTencentUi = false;
            bool hasTc = false;
            bool hasTcUi = false;
            bool hasCsd = false;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string rel = entry.FullName.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
                if (rel.Contains("simplified chinese/", StringComparison.Ordinal) && rel.EndsWith(".datc64", StringComparison.Ordinal)) hasSc = true;
                else if (rel.Contains("traditional chinese/", StringComparison.Ordinal) && rel.EndsWith(".datc64", StringComparison.Ordinal)) hasTc = true;
                else if (rel.EndsWith("uisettings.tencent.xml", StringComparison.Ordinal)) hasTencentUi = true;
                else if (rel.EndsWith("uisettings.traditional chinese.xml", StringComparison.Ordinal)) hasTcUi = true;
                else if (rel.EndsWith(".csd", StringComparison.Ordinal)) hasCsd = true;
            }

            if (hasTc || hasTcUi)
            {
                return PackZipKind.BuiltPatch;
            }

            if (hasSc || hasTencentUi)
            {
                return PackZipKind.CnSourcePack;
            }

            if (hasCsd)
            {
                return PackZipKind.CsdOnly;
            }
        }
        catch
        {
        }

        return PackZipKind.Unknown;
    }

    public string SourceKind { get; }

    public Dictionary<string, byte[]> DatTables { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, byte[]> CsdFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

    public byte[]? UiSettingsTencentXml { get; private set; }

    private CnDataSource(string sourceKind)
    {
        SourceKind = sourceKind;
    }

    public static CnDataSource Load(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new ArgumentException("国服数据源路径不能为空。", nameof(sourcePath));
        }

        if (File.Exists(sourcePath))
        {
            if (sourcePath.EndsWith(".ggpk", StringComparison.OrdinalIgnoreCase))
            {
                return LoadFromGgpk(sourcePath);
            }

            if (sourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                PackZipKind kind = ClassifyZip(sourcePath);
                if (kind == PackZipKind.BuiltPatch)
                {
                    throw new InvalidDataException(
                        $"该 ZIP 是已构建好的汉化补丁包，不是轻量国服数据包：{sourcePath}\n" +
                        $"请改为选择 {DefaultSourcePackFileName}（由菜单 [5] 导出），或直接用菜单 [2] 导入该补丁包。");
                }
                if (kind == PackZipKind.Unknown)
                {
                    throw new InvalidDataException($"该 ZIP 中未找到国服简中数据（data/balance/simplified chinese/*.datc64 或 .csd），无法作为国服数据源：{sourcePath}");
                }
                return LoadFromZip(sourcePath);
            }

            if (Path.GetFileName(sourcePath).Equals("_.index.bin", StringComparison.OrdinalIgnoreCase))
            {
                return LoadFromBundlesDirectory(Path.GetDirectoryName(sourcePath)!);
            }

            throw new NotSupportedException($"不支持的国服数据源文件类型: {sourcePath}");
        }

        if (Directory.Exists(sourcePath))
        {
            string ggpkInside = Path.Combine(sourcePath, "Content.ggpk");
            if (File.Exists(ggpkInside))
            {
                return LoadFromGgpk(ggpkInside);
            }

            string directIndex = Path.Combine(sourcePath, "_.index.bin");
            if (File.Exists(directIndex))
            {
                return LoadFromBundlesDirectory(sourcePath);
            }

            string bundles2Sub = Path.Combine(sourcePath, "Bundles2");
            if (File.Exists(Path.Combine(bundles2Sub, "_.index.bin")))
            {
                return LoadFromBundlesDirectory(bundles2Sub);
            }

            return LoadFromLooseFolder(sourcePath);
        }

        throw new FileNotFoundException($"未找到指定的国服数据源路径: {sourcePath}", sourcePath);
    }

    public void ExportPortablePack(string outputPath)
    {
        if (outputPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (File.Exists(outputPath)) File.Delete(outputPath);

            using ZipArchive archive = ZipFile.Open(outputPath, ZipArchiveMode.Create);
            foreach ((string tableName, byte[] data) in DatTables.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                WriteZipEntry(archive, $"data/balance/simplified chinese/{tableName}.datc64", data);
            }
            foreach ((string relPath, byte[] data) in CsdFiles.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                WriteZipEntry(archive, relPath, data);
            }
            if (UiSettingsTencentXml != null)
            {
                WriteZipEntry(archive, "metadata/ui/uisettings.tencent.xml", UiSettingsTencentXml);
            }
            return;
        }

        Directory.CreateDirectory(outputPath);
        foreach ((string tableName, byte[] data) in DatTables)
        {
            string dest = Path.Combine(outputPath, "data", "balance", "simplified chinese", $"{tableName}.datc64");
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.WriteAllBytes(dest, data);
        }

        foreach ((string relPath, byte[] data) in CsdFiles)
        {
            string dest = Path.Combine(outputPath, relPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.WriteAllBytes(dest, data);
        }

        if (UiSettingsTencentXml != null)
        {
            string dest = Path.Combine(outputPath, "metadata", "ui", "uisettings.tencent.xml");
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.WriteAllBytes(dest, UiSettingsTencentXml);
        }
    }

    private static CnDataSource LoadFromGgpk(string ggpkPath)
    {
        CnDataSource src = new($"国服 GGPK ({ggpkPath})");
        using FileStream fs = new(ggpkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using GGPK ggpk = new(fs, leaveOpen: false);
        if (!ggpk.Root.TryFindNode("Bundles2", out TreeNode? b2Node) || b2Node is not DirectoryRecord b2Dir)
        {
            throw new InvalidDataException($"国服 GGPK 中未找到 Bundles2 目录: {ggpkPath}");
        }
        if (!b2Dir.TryFindNode("_.index.bin", out TreeNode? idxNode) || idxNode is not GgpkFileRecord idxFile)
        {
            throw new InvalidDataException($"国服 GGPK 中未找到 Bundles2/_.index.bin: {ggpkPath}");
        }
        ManagedBundleIndex index = ManagedBundleIndex.Load(idxFile.Read(), new GgpkBundleProvider(b2Dir));
        index.ParsePaths();
        LoadFromBundleIndex(index, src);
        return src;
    }

    private static CnDataSource LoadFromBundlesDirectory(string bundlesDir)
    {
        CnDataSource src = new($"国服 Bundles2 ({bundlesDir})");
        string indexPath = Path.Combine(bundlesDir, "_.index.bin");
        byte[] idxBytes = File.ReadAllBytes(indexPath);
        ManagedBundleIndex index = ManagedBundleIndex.Load(idxBytes, new DirectoryBundleProvider(bundlesDir));
        index.ParsePaths();
        LoadFromBundleIndex(index, src);
        return src;
    }

    private static void LoadFromBundleIndex(ManagedBundleIndex index, CnDataSource src)
    {
        List<ManagedFileRecord> targets = [];

        List<ManagedFileRecord> scDirFiles = index.Files.Values
            .Where(f => f.Path != null
                     && f.Path.StartsWith("data/balance/simplified chinese/", StringComparison.OrdinalIgnoreCase)
                     && f.Path.EndsWith(".datc64", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (scDirFiles.Count > 0)
        {
            targets.AddRange(scDirFiles);
        }
        else
        {
            targets.AddRange(index.Files.Values.Where(f =>
                f.Path != null
                && f.Path.StartsWith("data/balance/", StringComparison.OrdinalIgnoreCase)
                && f.Path.Count(c => c == '/') == 2
                && f.Path.EndsWith(".datc64", StringComparison.OrdinalIgnoreCase)));
        }

        targets.AddRange(index.Files.Values.Where(f =>
            f.Path != null
            && f.Path.StartsWith("data/statdescriptions/", StringComparison.OrdinalIgnoreCase)
            && f.Path.EndsWith(".csd", StringComparison.OrdinalIgnoreCase)));

        if (index.TryGetFile("metadata/ui/uisettings.tencent.xml", out ManagedFileRecord? uiRec) && uiRec != null)
        {
            targets.Add(uiRec);
        }

        index.Extract(targets, (rec, data) =>
        {
            if (rec.Path == null) return;
            string p = rec.Path.ToLowerInvariant();
            if (p.EndsWith(".datc64", StringComparison.Ordinal))
            {
                src.DatTables[Path.GetFileNameWithoutExtension(p)] = data;
            }
            else if (p.EndsWith(".csd", StringComparison.Ordinal))
            {
                src.CsdFiles[p] = data;
            }
            else if (p == "metadata/ui/uisettings.tencent.xml")
            {
                src.UiSettingsTencentXml = data;
            }
        });
    }

    private static CnDataSource LoadFromLooseFolder(string folder)
    {
        CnDataSource src = new($"轻量国服目录 ({folder})");

        foreach (string file in Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(folder, file).Replace('\\', '/').ToLowerInvariant();
            if (rel.EndsWith(".datc64", StringComparison.Ordinal))
            {
                string tableName = Path.GetFileNameWithoutExtension(rel);
                bool isScPath = rel.Contains("simplified chinese/", StringComparison.Ordinal);
                if (isScPath || !src.DatTables.ContainsKey(tableName))
                {
                    src.DatTables[tableName] = File.ReadAllBytes(file);
                }
            }
            else if (rel.EndsWith(".csd", StringComparison.Ordinal))
            {
                string key = NormalizeCsdPath(rel);
                src.CsdFiles[key] = File.ReadAllBytes(file);
            }
            else if (rel.EndsWith("uisettings.tencent.xml", StringComparison.Ordinal))
            {
                src.UiSettingsTencentXml = File.ReadAllBytes(file);
            }
        }

        return src;
    }

    private static CnDataSource LoadFromZip(string zipPath)
    {
        CnDataSource src = new($"轻量国服 ZIP ({zipPath})");
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (entry.Length == 0 || string.IsNullOrEmpty(entry.Name)) continue;
            string rel = entry.FullName.Replace('\\', '/').TrimStart('/').ToLowerInvariant();

            if (rel.EndsWith(".datc64", StringComparison.Ordinal))
            {
                string tableName = Path.GetFileNameWithoutExtension(rel);
                bool isScPath = rel.Contains("simplified chinese/", StringComparison.Ordinal);
                if (isScPath || !src.DatTables.ContainsKey(tableName))
                {
                    src.DatTables[tableName] = ReadEntryBytes(entry);
                }
            }
            else if (rel.EndsWith(".csd", StringComparison.Ordinal))
            {
                src.CsdFiles[NormalizeCsdPath(rel)] = ReadEntryBytes(entry);
            }
            else if (rel.EndsWith("uisettings.tencent.xml", StringComparison.Ordinal))
            {
                src.UiSettingsTencentXml = ReadEntryBytes(entry);
            }
        }
        return src;
    }

    private static string NormalizeCsdPath(string rel)
    {
        int idx = rel.IndexOf("data/statdescriptions/", StringComparison.Ordinal);
        if (idx >= 0) return rel[idx..];
        int subIdx = rel.IndexOf("statdescriptions/", StringComparison.Ordinal);
        if (subIdx >= 0) return "data/" + rel[subIdx..];
        return "data/statdescriptions/" + rel;
    }

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using Stream s = entry.Open();
        using MemoryStream ms = new((int)Math.Min(entry.Length, int.MaxValue));
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static void WriteZipEntry(ZipArchive archive, string entryPath, byte[] data)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
        using Stream s = entry.Open();
        s.Write(data, 0, data.Length);
    }
}
