using System.Text.Json;
using LibGGPK3;
using LibGGPK3.Records;
using Poe2CnPatcher.Core.Bundles;
using GgpkFileRecord = LibGGPK3.Records.FileRecord;

namespace Poe2CnPatcher.Core;

public enum ClientContainerKind
{
    StandaloneGgpk,
    LooseBundles2
}

public sealed class ClientIndexSession : IDisposable
{
    private readonly GGPK? _ggpk;
    private readonly FileStream? _stream;

    public ManagedBundleIndex Index { get; }
    public ClientContainerKind Kind { get; }
    public uint? GgpkVersion { get; }
    public string Description { get; }

    internal ClientIndexSession(GGPK ggpk, FileStream stream, ManagedBundleIndex index, string description)
    {
        _ggpk = ggpk;
        _stream = stream;
        Index = index;
        Kind = ClientContainerKind.StandaloneGgpk;
        GgpkVersion = ggpk.Version;
        Description = description;
    }

    internal ClientIndexSession(ManagedBundleIndex index, string description)
    {
        Index = index;
        Kind = ClientContainerKind.LooseBundles2;
        GgpkVersion = null;
        Description = description;
    }

    public void Dispose()
    {
        _ggpk?.Dispose();
        _stream?.Dispose();
    }
}

public sealed class ClientTarget
{
    public ClientContainerKind Kind { get; }
    public string GameRootDir { get; }
    public string DisplayPath { get; }
    public string? GgpkPath { get; }
    public string? Bundles2Dir { get; }
    public string? IndexFilePath { get; }

    public bool IsStandaloneGgpk => Kind == ClientContainerKind.StandaloneGgpk;
    public bool IsLooseBundles2 => Kind == ClientContainerKind.LooseBundles2;

    private ClientTarget(
        ClientContainerKind kind,
        string gameRootDir,
        string displayPath,
        string? ggpkPath,
        string? bundles2Dir,
        string? indexFilePath)
    {
        Kind = kind;
        GameRootDir = gameRootDir;
        DisplayPath = displayPath;
        GgpkPath = ggpkPath;
        Bundles2Dir = bundles2Dir;
        IndexFilePath = indexFilePath;
    }

    public static ClientTarget Resolve(string inputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath))
        {
            throw new ArgumentException("未提供有效的国际服客户端路径。", nameof(inputPath));
        }

        string trimmed = CleanRawPath(inputPath);
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("未提供有效的国际服客户端路径。", nameof(inputPath));
        }

        if (File.Exists(trimmed))
        {
            string fullFile = Path.GetFullPath(trimmed);
            string fileName = Path.GetFileName(fullFile);

            if (fullFile.EndsWith(".ggpk", StringComparison.OrdinalIgnoreCase))
            {
                string gameRoot = Path.GetDirectoryName(fullFile) ?? Environment.CurrentDirectory;
                return new ClientTarget(
                    ClientContainerKind.StandaloneGgpk,
                    gameRoot,
                    fullFile,
                    fullFile,
                    null,
                    null);
            }

            if (fileName.Equals("_.index.bin", StringComparison.OrdinalIgnoreCase))
            {
                string bundles2Dir = Path.GetDirectoryName(fullFile) ?? Environment.CurrentDirectory;
                string gameRoot = DeriveGameRootFromBundlesDir(bundles2Dir);
                return new ClientTarget(
                    ClientContainerKind.LooseBundles2,
                    gameRoot,
                    gameRoot,
                    null,
                    bundles2Dir,
                    fullFile);
            }

            string? fileDir = Path.GetDirectoryName(fullFile);
            if (!string.IsNullOrEmpty(fileDir))
            {
                ClientTarget? fromDir = TryResolveFromDirectoryOrBackup(fileDir);
                if (fromDir != null)
                {
                    return fromDir;
                }
            }

            throw new NotSupportedException($"不支持的国际服客户端文件: {fullFile}（请拖入游戏根目录、Content.ggpk 或 Bundles2\\_.index.bin）");
        }

        if (Directory.Exists(trimmed))
        {
            string fullDir = Path.GetFullPath(trimmed).TrimEnd('\\', '/');
            ClientTarget? resolved = TryResolveFromDirectoryOrBackup(fullDir);
            if (resolved != null)
            {
                return resolved;
            }

            throw new FileNotFoundException(
                $"指定目录下未找到 Content.ggpk（独立端）或 Bundles2\\_.index.bin（Steam / Epic 端）: {fullDir}",
                fullDir);
        }

        throw new FileNotFoundException(
            $"未找到国际服客户端路径（Content.ggpk 或 Steam / Epic 游戏目录）: {trimmed}",
            trimmed);
    }

    private static string CleanRawPath(string raw)
    {
        string s = raw.Trim().Trim('\uFEFF').Trim();
        if (s.StartsWith("& ", StringComparison.Ordinal))
        {
            s = s[2..].Trim();
        }
        return s.Trim('"', '\'').Trim();
    }

    private static ClientTarget? TryResolveFromDirectoryOrBackup(string dir)
    {
        ClientTarget? direct = TryResolveDirectoryDirect(dir);
        if (direct != null)
        {
            return direct;
        }

        string metaFile = Path.Combine(dir, "backup_meta.json");
        if (File.Exists(metaFile))
        {
            string? targetFromMeta = TryReadClientPathFromBackupMeta(metaFile);
            if (!string.IsNullOrWhiteSpace(targetFromMeta) && !string.Equals(Path.GetFullPath(targetFromMeta).TrimEnd('\\', '/'), dir, StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(targetFromMeta) && targetFromMeta.EndsWith(".ggpk", StringComparison.OrdinalIgnoreCase))
                {
                    string fullFile = Path.GetFullPath(targetFromMeta);
                    string gameRoot = Path.GetDirectoryName(fullFile) ?? Environment.CurrentDirectory;
                    return new ClientTarget(ClientContainerKind.StandaloneGgpk, gameRoot, fullFile, fullFile, null, null);
                }
                if (Directory.Exists(targetFromMeta))
                {
                    ClientTarget? fromMetaDir = TryResolveDirectoryDirect(Path.GetFullPath(targetFromMeta).TrimEnd('\\', '/'));
                    if (fromMetaDir != null)
                    {
                        return fromMetaDir;
                    }
                }
            }
        }

        string folderName = Path.GetFileName(dir);
        bool isKnownSubFolder = folderName.Equals("Poe2CnPatcher.bak", StringComparison.OrdinalIgnoreCase)
            || folderName.Equals("Bundles2", StringComparison.OrdinalIgnoreCase)
            || File.Exists(Path.Combine(dir, "original_index.bin"))
            || File.Exists(metaFile);

        if (isKnownSubFolder)
        {
            string? parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrEmpty(parent))
            {
                return TryResolveDirectoryDirect(parent.TrimEnd('\\', '/'));
            }
        }

        return null;
    }

    private static ClientTarget? TryResolveDirectoryDirect(string fullDir)
    {
        string ggpkInside = Path.Combine(fullDir, "Content.ggpk");
        if (File.Exists(ggpkInside))
        {
            return new ClientTarget(
                ClientContainerKind.StandaloneGgpk,
                fullDir,
                ggpkInside,
                ggpkInside,
                null,
                null);
        }

        string bundles2Sub = Path.Combine(fullDir, "Bundles2");
        string subIndex = Path.Combine(bundles2Sub, "_.index.bin");
        if (File.Exists(subIndex))
        {
            return new ClientTarget(
                ClientContainerKind.LooseBundles2,
                fullDir,
                fullDir,
                null,
                bundles2Sub,
                subIndex);
        }

        string directIndex = Path.Combine(fullDir, "_.index.bin");
        if (File.Exists(directIndex))
        {
            string gameRoot = DeriveGameRootFromBundlesDir(fullDir);
            return new ClientTarget(
                ClientContainerKind.LooseBundles2,
                gameRoot,
                gameRoot,
                null,
                fullDir,
                directIndex);
        }

        return null;
    }

    private static string? TryReadClientPathFromBackupMeta(string metaFile)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(metaFile));
            if (doc.RootElement.TryGetProperty("GgpkPath", out JsonElement prop)
                && prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString()?.Trim();
            }
        }
        catch
        {
        }
        return null;
    }

    public ClientIndexSession OpenReadOnly()
    {
        if (IsStandaloneGgpk)
        {
            FileStream fs = new(GgpkPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            GGPK? ggpk = null;
            try
            {
                ggpk = new GGPK(fs, leaveOpen: true);
                if (!ggpk.Root.TryFindNode("Bundles2", out TreeNode? b2Node) || b2Node is not DirectoryRecord b2Dir)
                {
                    throw new InvalidDataException($"无法在 GGPK 中定位 Bundles2 目录: {GgpkPath}");
                }
                if (!b2Dir.TryFindNode("_.index.bin", out TreeNode? idxNode) || idxNode is not GgpkFileRecord idxFile)
                {
                    throw new InvalidDataException($"无法在 GGPK 中定位 Bundles2/_.index.bin: {GgpkPath}");
                }

                byte[] idxBytes = idxFile.Read();
                ManagedBundleIndex index = ManagedBundleIndex.Load(idxBytes, new GgpkBundleProvider(b2Dir));
                return new ClientIndexSession(ggpk, fs, index, $"GGG 独立客户端 ({GgpkPath})");
            }
            catch
            {
                ggpk?.Dispose();
                fs.Dispose();
                throw;
            }
        }

        byte[] looseIdxBytes = File.ReadAllBytes(IndexFilePath!);
        ManagedBundleIndex looseIndex = ManagedBundleIndex.Load(looseIdxBytes, new DirectoryBundleProvider(Bundles2Dir!));
        return new ClientIndexSession(looseIndex, $"Bundles2 散包客户端 ({GameRootDir})");
    }

    private static string DeriveGameRootFromBundlesDir(string bundlesDir)
    {
        string trimmed = Path.GetFullPath(bundlesDir).TrimEnd('\\', '/');
        if (Path.GetFileName(trimmed).Equals("Bundles2", StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Path.GetDirectoryName(trimmed);
            if (!string.IsNullOrEmpty(parent))
            {
                return parent;
            }
        }
        return trimmed;
    }
}
