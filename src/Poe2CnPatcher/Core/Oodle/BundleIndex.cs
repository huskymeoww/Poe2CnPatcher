using System.Buffers.Binary;
using System.Text;
using LibGGPK3.Records;
using GgpkFileRecord = LibGGPK3.Records.FileRecord;

namespace Poe2CnPatcher.Core.Bundles;

public interface IBundleProvider
{
    byte[] ReadBundleBytes(string relativeBundlePath);
}

public sealed class GgpkBundleProvider(DirectoryRecord bundles2Directory) : IBundleProvider
{
    public byte[] ReadBundleBytes(string relativeBundlePath)
    {
        string clean = relativeBundlePath.Replace('\\', '/').TrimStart('/');
        if (!bundles2Directory.TryFindNode(clean, out TreeNode? node) || node is not GgpkFileRecord fileRecord)
        {
            throw new FileNotFoundException($"无法在 GGPK 的 Bundles2 中找到 Bundle 文件: {clean}", clean);
        }
        return fileRecord.Read();
    }
}

public sealed class DirectoryBundleProvider(string bundles2Directory) : IBundleProvider
{
    private readonly string _root = System.IO.Path.GetFullPath(bundles2Directory).TrimEnd('\\', '/');

    public byte[] ReadBundleBytes(string relativeBundlePath)
    {
        string clean = relativeBundlePath.Replace('\\', '/').TrimStart('/');
        string full = System.IO.Path.GetFullPath(System.IO.Path.Combine(_root, clean.Replace('/', System.IO.Path.DirectorySeparatorChar)));
        string prefix = _root + System.IO.Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"检测到非法 Bundle 相对路径: {relativeBundlePath}");
        }
        return File.ReadAllBytes(full);
    }
}

public sealed class ManagedBundleRecord
{
    public int Index { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Path => Name + ".bundle.bin";
    public int UncompressedSize { get; set; }
}

public sealed class ManagedFileRecord
{
    private readonly ManagedBundleIndex _owner;

    public ulong Hash { get; init; }
    public int BundleIndex { get; set; }
    public int Offset { get; set; }
    public int Size { get; set; }
    public string? Path { get; internal set; }

    public ManagedBundleRecord BundleRecord => _owner.Bundles[BundleIndex];

    internal ManagedFileRecord(ManagedBundleIndex owner)
    {
        _owner = owner;
    }

    public void Redirect(ManagedBundleRecord hostBundle, int newOffset, int newSize)
    {
        BundleIndex = hostBundle.Index;
        Offset = newOffset;
        Size = newSize;
    }

    public byte[] Read() => _owner.ReadFile(this);
}

public sealed class ManagedDirectoryRecord
{
    public ulong Hash { get; init; }
    public int Offset { get; init; }
    public int Size { get; init; }
    public int RecursiveSize { get; init; }
}

public sealed class ManagedBundleIndex
{
    private readonly IBundleProvider? _provider;
    private readonly byte[] _rawPathRepBundleBytes;
    private readonly Dictionary<ulong, ManagedFileRecord> _filesByHash;
    private readonly Dictionary<string, ManagedFileRecord> _filesByPath = new(StringComparer.OrdinalIgnoreCase);
    private bool _pathsParsed;

    public List<ManagedBundleRecord> Bundles { get; }
    public List<ManagedFileRecord> FileList { get; }
    public IReadOnlyDictionary<ulong, ManagedFileRecord> Files => _filesByHash;
    public List<ManagedDirectoryRecord> Directories { get; }

    private ManagedBundleIndex(
        IBundleProvider? provider,
        List<ManagedBundleRecord> bundles,
        List<ManagedFileRecord> fileList,
        Dictionary<ulong, ManagedFileRecord> filesByHash,
        List<ManagedDirectoryRecord> directories,
        byte[] rawPathRepBundleBytes)
    {
        _provider = provider;
        Bundles = bundles;
        FileList = fileList;
        _filesByHash = filesByHash;
        Directories = directories;
        _rawPathRepBundleBytes = rawPathRepBundleBytes;
    }

    public static ManagedBundleIndex Load(ReadOnlySpan<byte> compressedIndexBytes, IBundleProvider? provider = null)
    {
        byte[] payload = BundleCodec.DecompressAll(compressedIndexBytes);
        ReadOnlySpan<byte> span = payload;
        int cursor = 0;

        int bundleCount = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(cursor, 4));
        cursor += 4;
        if (bundleCount < 0)
        {
            throw new InvalidDataException($"索引 Bundle 数量异常: {bundleCount}");
        }

        List<ManagedBundleRecord> bundles = new(bundleCount);
        for (int i = 0; i < bundleCount; i++)
        {
            int nameLen = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(cursor, 4));
            cursor += 4;
            string name = Encoding.UTF8.GetString(span.Slice(cursor, nameLen));
            cursor += nameLen;
            int uncompSize = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(cursor, 4));
            cursor += 4;

            bundles.Add(new ManagedBundleRecord
            {
                Index = i,
                Name = name,
                UncompressedSize = uncompSize
            });
        }

        int fileCount = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(cursor, 4));
        cursor += 4;
        if (fileCount < 0)
        {
            throw new InvalidDataException($"索引文件数量异常: {fileCount}");
        }

        List<ManagedFileRecord> fileList = new(fileCount);
        Dictionary<ulong, ManagedFileRecord> filesByHash = new(fileCount);
        List<ManagedDirectoryRecord> directories = [];

        ManagedBundleIndex index = new(provider, bundles, fileList, filesByHash, directories, []);

        for (int i = 0; i < fileCount; i++)
        {
            ulong hash = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(cursor, 8));
            int bundleIdx = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(cursor + 8, 4));
            int offset = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(cursor + 12, 4));
            int size = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(cursor + 16, 4));
            cursor += 20;

            ManagedFileRecord rec = new(index)
            {
                Hash = hash,
                BundleIndex = bundleIdx,
                Offset = offset,
                Size = size
            };
            fileList.Add(rec);
            filesByHash[hash] = rec;
        }

        int dirCount = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(cursor, 4));
        cursor += 4;
        if (dirCount < 0)
        {
            throw new InvalidDataException($"索引目录数量异常: {dirCount}");
        }

        directories.Capacity = dirCount;
        for (int i = 0; i < dirCount; i++)
        {
            ulong hash = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(cursor, 8));
            int offset = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(cursor + 8, 4));
            int size = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(cursor + 12, 4));
            int recSize = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(cursor + 16, 4));
            cursor += 20;

            directories.Add(new ManagedDirectoryRecord
            {
                Hash = hash,
                Offset = offset,
                Size = size,
                RecursiveSize = recSize
            });
        }

        byte[] rawPathRep = span.Slice(cursor).ToArray();
        return new ManagedBundleIndex(provider, bundles, fileList, filesByHash, directories, rawPathRep)
            .RebindOwner();
    }

    private ManagedBundleIndex RebindOwner()
    {
        for (int i = 0; i < FileList.Count; i++)
        {
            ManagedFileRecord old = FileList[i];
            ManagedFileRecord rebound = new(this)
            {
                Hash = old.Hash,
                BundleIndex = old.BundleIndex,
                Offset = old.Offset,
                Size = old.Size,
                Path = old.Path
            };
            FileList[i] = rebound;
            _filesByHash[rebound.Hash] = rebound;
        }
        return this;
    }

    public int ParsePaths()
    {
        if (_pathsParsed)
        {
            return FileList.Count - _filesByPath.Count;
        }

        byte[] pathRepRaw = BundleCodec.DecompressAll(_rawPathRepBundleBytes);
        ReadOnlySpan<byte> data = pathRepRaw;
        List<string> bases = new(64);
        int matched = 0;

        foreach (ManagedDirectoryRecord dir in Directories)
        {
            if (dir.Size <= 0 || dir.Offset < 0 || dir.Offset + dir.Size > data.Length)
            {
                continue;
            }

            ReadOnlySpan<byte> slice = data.Slice(dir.Offset, dir.Size);
            int pos = 0;
            bool basePhase = false;
            bases.Clear();

            while (pos + 4 <= slice.Length)
            {
                uint cmd = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(pos, 4));
                pos += 4;

                if (cmd == 0)
                {
                    basePhase = !basePhase;
                    if (basePhase)
                    {
                        bases.Clear();
                    }
                    continue;
                }

                int zeroIdx = slice.Slice(pos).IndexOf((byte)0);
                if (zeroIdx < 0)
                {
                    break;
                }

                string suffix = zeroIdx == 0
                    ? string.Empty
                    : Encoding.UTF8.GetString(slice.Slice(pos, zeroIdx));
                pos += zeroIdx + 1;

                int baseIdx = (int)(cmd - 1);
                string fullPath = baseIdx >= 0 && baseIdx < bases.Count
                    ? bases[baseIdx] + suffix
                    : suffix;

                if (basePhase)
                {
                    bases.Add(fullPath);
                }
                else if (fullPath.Length > 0)
                {
                    ulong h = ComputeMurmurHash64A(fullPath);
                    if (_filesByHash.TryGetValue(h, out ManagedFileRecord? rec))
                    {
                        if (rec.Path == null)
                        {
                            matched++;
                        }
                        rec.Path = fullPath;
                        _filesByPath[fullPath] = rec;
                    }
                }
            }
        }

        _pathsParsed = true;
        return Math.Max(0, _filesByHash.Count - matched);
    }

    public bool TryGetFile(string path, out ManagedFileRecord? record)
    {
        string normalized = path.Replace('\\', '/').TrimStart('/');
        if (_filesByPath.TryGetValue(normalized, out record))
        {
            return true;
        }

        ulong hash = ComputeMurmurHash64A(normalized);
        if (_filesByHash.TryGetValue(hash, out record))
        {
            record.Path ??= normalized;
            return true;
        }

        record = null;
        return false;
    }

    public byte[] ReadFile(ManagedFileRecord record)
    {
        if (_provider == null)
        {
            throw new InvalidOperationException("当前索引未绑定 Bundle 读取器，无法提取文件内容。");
        }
        if (record.Size <= 0)
        {
            return [];
        }

        string bundlePath = Bundles[record.BundleIndex].Path;
        byte[] bundleBytes = _provider.ReadBundleBytes(bundlePath);
        return BundleCodec.DecompressRange(bundleBytes, record.Offset, record.Size);
    }

    public void Extract(
        IEnumerable<ManagedFileRecord> records,
        Action<ManagedFileRecord, byte[]> onExtracted)
    {
        if (_provider == null)
        {
            throw new InvalidOperationException("当前索引未绑定 Bundle 读取器，无法提取文件内容。");
        }

        List<ManagedFileRecord> list = records as List<ManagedFileRecord> ?? records.ToList();
        if (list.Count == 0)
        {
            return;
        }

        Dictionary<int, List<(int Offset, int Size, int RequestIndex)>> byBundle = new();
        for (int i = 0; i < list.Count; i++)
        {
            ManagedFileRecord rec = list[i];
            if (!byBundle.TryGetValue(rec.BundleIndex, out var group))
            {
                group = [];
                byBundle[rec.BundleIndex] = group;
            }
            group.Add((rec.Offset, rec.Size, i));
        }

        foreach ((int bundleIdx, var reqs) in byBundle)
        {
            string bundlePath = Bundles[bundleIdx].Path;
            byte[] bundleBytes = _provider.ReadBundleBytes(bundlePath);
            BundleCodec.ExtractRanges(bundleBytes, reqs, (reqIdx, data) =>
            {
                onExtracted(list[reqIdx], data);
            });
        }
    }

    public byte[] SerializeAndCompress()
    {
        int estimatedSize = 12
            + Bundles.Sum(b => 8 + Encoding.UTF8.GetByteCount(b.Name))
            + FileList.Count * 20
            + Directories.Count * 20
            + _rawPathRepBundleBytes.Length;

        using MemoryStream ms = new(estimatedSize);
        using (BinaryWriter bw = new(ms, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(Bundles.Count);
            foreach (ManagedBundleRecord b in Bundles)
            {
                byte[] nameBytes = Encoding.UTF8.GetBytes(b.Name);
                bw.Write(nameBytes.Length);
                bw.Write(nameBytes);
                bw.Write(b.UncompressedSize);
            }

            bw.Write(FileList.Count);
            foreach (ManagedFileRecord f in FileList)
            {
                bw.Write(f.Hash);
                bw.Write(f.BundleIndex);
                bw.Write(f.Offset);
                bw.Write(f.Size);
            }

            bw.Write(Directories.Count);
            foreach (ManagedDirectoryRecord d in Directories)
            {
                bw.Write(d.Hash);
                bw.Write(d.Offset);
                bw.Write(d.Size);
                bw.Write(d.RecursiveSize);
            }

            bw.Write(_rawPathRepBundleBytes);
        }

        return BundleCodec.Compress(ms.GetBuffer().AsSpan(0, (int)ms.Length));
    }

    public static ulong ComputeMurmurHash64A(string path)
    {
        byte[] data = Encoding.UTF8.GetBytes(path.ToLowerInvariant());
        const ulong m = 0xC6A4A7935BD1E995UL;
        const int r = 47;
        ulong h = 0x1337B33FUL ^ ((ulong)data.Length * m);

        int blocks = data.Length / 8;
        for (int i = 0; i < blocks; i++)
        {
            ulong k = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(i * 8, 8));
            k *= m;
            k ^= k >> r;
            k *= m;
            h ^= k;
            h *= m;
        }

        int remOffset = blocks * 8;
        int rem = data.Length & 7;
        if (rem >= 7) h ^= (ulong)data[remOffset + 6] << 48;
        if (rem >= 6) h ^= (ulong)data[remOffset + 5] << 40;
        if (rem >= 5) h ^= (ulong)data[remOffset + 4] << 32;
        if (rem >= 4) h ^= (ulong)data[remOffset + 3] << 24;
        if (rem >= 3) h ^= (ulong)data[remOffset + 2] << 16;
        if (rem >= 2) h ^= (ulong)data[remOffset + 1] << 8;
        if (rem >= 1)
        {
            h ^= data[remOffset];
            h *= m;
        }

        h ^= h >> r;
        h *= m;
        h ^= h >> r;
        return h;
    }
}
