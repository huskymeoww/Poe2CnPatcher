using System.Buffers;
using System.Runtime.InteropServices;

namespace Poe2CnPatcher.Core.Bundles;

public enum OodleEngineKind
{
    OfficialDll,
    BuiltInOpenSource
}

public static unsafe class OodleCodec
{
    public const int CompressorKraken = 8;
    public const int CompressorMermaid = 9;
    public const int CompressorSelkie = 11;
    public const int CompressorHydra = 12;
    public const int CompressorLeviathan = 13;

    private const int CompressionLevelNormal = 4;
    private const int MaxQuantumSize = 262144;

    private sealed class OfficialBindings
    {
        public required ResolvedOodleInfo Info { get; init; }
        public required nint LibraryHandle { get; init; }
        public required delegate* unmanaged[Stdcall]<int, byte*, nuint, byte*, int, nint, nuint, nuint, nint, nuint, nint> Compress { get; init; }
        public required delegate* unmanaged[Stdcall]<byte*, nuint, byte*, nuint, int, int, int, nint, nuint, nint, nint, nint, nuint, int, nint> Decompress { get; init; }
    }

    private static readonly object SyncLock = new();
    private static bool _initialized;
    private static OfficialBindings? _official;

    internal static bool ForceBuiltInForTesting { get; set; }

    public static OodleEngineKind ActiveEngine
    {
        get
        {
            if (ForceBuiltInForTesting)
            {
                return OodleEngineKind.BuiltInOpenSource;
            }
            EnsureInitialized();
            return _official != null ? OodleEngineKind.OfficialDll : OodleEngineKind.BuiltInOpenSource;
        }
    }

    public static ResolvedOodleInfo? ActiveOfficialDllInfo
    {
        get
        {
            if (ForceBuiltInForTesting)
            {
                return null;
            }
            EnsureInitialized();
            return _official?.Info;
        }
    }

    public static string ActiveEngineSummary
    {
        get
        {
            ResolvedOodleInfo? info = ActiveOfficialDllInfo;
            return info != null
                ? $"Oodle 官方库 ({Path.GetFileName(info.Path)})"
                : "内置开源引擎已就绪（无需 oo2core.dll）";
        }
    }

    public static void EnsureInitialized(bool forceRefresh = false)
    {
        lock (SyncLock)
        {
            if (_initialized && !forceRefresh)
            {
                return;
            }

            if (forceRefresh)
            {
                OodleResolver.ResetCache();
            }

            ResolvedOodleInfo? resolved = OodleResolver.ResolveAvailable(forceRefresh);
            if (resolved != null)
            {
                if (_official != null && string.Equals(_official.Info.Path, resolved.Path, StringComparison.OrdinalIgnoreCase))
                {
                    _initialized = true;
                    return;
                }

                if (TryBindOfficial(resolved, out OfficialBindings? bindings))
                {
                    _official = bindings;
                    _initialized = true;
                    return;
                }
            }

            _official = null;
            _initialized = true;
        }
    }

    public static void DecompressChunk(ReadOnlySpan<byte> compressed, Span<byte> destination)
    {
        if (destination.IsEmpty)
        {
            return;
        }

        OfficialBindings? official = ForceBuiltInForTesting ? null : GetOfficialBindings();
        if (official != null)
        {
            fixed (byte* srcPtr = compressed)
            fixed (byte* dstPtr = destination)
            {
                nint decoded = official.Decompress(
                    srcPtr,
                    (nuint)compressed.Length,
                    dstPtr,
                    (nuint)destination.Length,
                    1, 0, 0,
                    nint.Zero, 0,
                    nint.Zero, nint.Zero,
                    nint.Zero, 0,
                    0);
                if (decoded == destination.Length)
                {
                    return;
                }
            }
        }

        int openResult = OozDecoder.Decompress(compressed, destination);
        if (openResult != destination.Length)
        {
            throw new InvalidDataException(
                $"Oodle 数据块解压失败（期望输出 {destination.Length} 字节，实际返回 {openResult}，压缩流长度 {compressed.Length} 字节）。");
        }
    }

    public static byte[] CompressChunk(ReadOnlySpan<byte> raw, out int compressorCode)
    {
        compressorCode = CompressorMermaid;

        if (raw.IsEmpty)
        {
            return [];
        }

        OfficialBindings? official = ForceBuiltInForTesting ? null : GetOfficialBindings();
        if (official != null)
        {
            int cap = raw.Length + 65536;
            byte[] rented = ArrayPool<byte>.Shared.Rent(cap);
            try
            {
                fixed (byte* srcPtr = raw)
                fixed (byte* dstPtr = rented)
                {
                    nint written = official.Compress(
                        CompressorMermaid,
                        srcPtr,
                        (nuint)raw.Length,
                        dstPtr,
                        CompressionLevelNormal,
                        nint.Zero,
                        0,
                        0,
                        nint.Zero,
                        0);
                    if (written > 0 && written <= cap)
                    {
                        byte[] result = new byte[(int)written];
                        rented.AsSpan(0, (int)written).CopyTo(result);
                        return result;
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        return EncodeUncompressedMermaidFrames(raw);
    }

    public static byte[] EncodeUncompressedMermaidFrames(ReadOnlySpan<byte> raw)
    {
        if (raw.IsEmpty)
        {
            return [];
        }

        int quantumCount = (raw.Length + MaxQuantumSize - 1) / MaxQuantumSize;
        byte[] output = new byte[raw.Length + quantumCount * 2];
        int srcOff = 0;
        int dstOff = 0;

        while (srcOff < raw.Length)
        {
            int take = Math.Min(MaxQuantumSize, raw.Length - srcOff);
            output[dstOff++] = 0xCC;
            output[dstOff++] = 0x0A;
            raw.Slice(srcOff, take).CopyTo(output.AsSpan(dstOff, take));
            srcOff += take;
            dstOff += take;
        }

        return output;
    }

    private static OfficialBindings? GetOfficialBindings()
    {
        EnsureInitialized();
        return _official;
    }

    private static bool TryBindOfficial(ResolvedOodleInfo info, out OfficialBindings? bindings)
    {
        bindings = null;
        if (!NativeLibrary.TryLoad(info.Path, out nint handle))
        {
            return false;
        }

        if (!NativeLibrary.TryGetExport(handle, "OodleLZ_Compress", out nint compPtr)
            || !NativeLibrary.TryGetExport(handle, "OodleLZ_Decompress", out nint decPtr))
        {
            NativeLibrary.Free(handle);
            return false;
        }

        bindings = new OfficialBindings
        {
            Info = info,
            LibraryHandle = handle,
            Compress = (delegate* unmanaged[Stdcall]<int, byte*, nuint, byte*, int, nint, nuint, nuint, nint, nuint, nint>)compPtr,
            Decompress = (delegate* unmanaged[Stdcall]<byte*, nuint, byte*, nuint, int, int, int, nint, nuint, nint, nint, nint, nuint, int, nint>)decPtr
        };
        return true;
    }
}
