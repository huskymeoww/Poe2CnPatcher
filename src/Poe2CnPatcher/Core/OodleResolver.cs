using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Poe2CnPatcher.Core;

public sealed record ResolvedOodleInfo(string Path, string DiscoverySource);

public static partial class OodleResolver
{
    private const int ExternalScanBudgetMs = 5000;

    private static readonly string[] RequiredExports =
    [
        "OodleLZ_Compress",
        "OodleLZ_Decompress",
        "OodleLZ_GetCompressedBufferSizeNeeded",
        "OodleLZ_GetCompressScratchMemBound",
        "OodleLZDecoder_MemorySizeNeeded"
    ];

    private static readonly HashSet<string> SkipDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".vs",
        "node_modules",
        "content",
        "paks",
        "shaders",
        "shadercache",
        "movies",
        "videos",
        "audio",
        "sounds",
        "textures",
        "assets",
        "localization",
        "saved",
        "logs",
        "cache",
        "temp",
        "screenshots",
        "workshop",
        "mods",
        "_commonredist",
        "redist",
        "directx",
        "vcredist",
        "dotnet",
        "bundles2",
        "anticheatexpert",
        "shadercachevulkan",
        "shadercached3d12"
    };

    private static readonly string[] SkipUninstallPathKeywords =
    [
        @"\windows\",
        @"\microsoft",
        @"\nvidia",
        @"\intel",
        @"\amd\",
        @"\google\",
        @"\mozilla",
        @"\python",
        @"\nodejs",
        @"\git\",
        @"\dotnet\",
        @"\java\",
        @"\adobe\",
        @"\jetbrains\"
    ];

    private static readonly object SyncLock = new();
    private static bool _registered;
    private static string? _customDllPath;
    private static bool _cacheInitialized;
    private static ResolvedOodleInfo? _cachedResolved;

    public static void Register(string? customDllPath = null)
    {
        lock (SyncLock)
        {
            _customDllPath = customDllPath;
            _cacheInitialized = false;
            _cachedResolved = null;

            if (_registered)
            {
                return;
            }

            Assembly libBundleAssembly = typeof(LibBundle3.Oodle).Assembly;
            NativeLibrary.SetDllImportResolver(libBundleAssembly, Resolve);
            _registered = true;
        }
    }

    public static void ResetCache()
    {
        lock (SyncLock)
        {
            _cacheInitialized = false;
            _cachedResolved = null;
        }
    }

    public static ResolvedOodleInfo? ResolveAvailable(bool forceRefresh = false)
    {
        lock (SyncLock)
        {
            if (_cacheInitialized && !forceRefresh)
            {
                return _cachedResolved;
            }

            _cachedResolved = DiscoverCompatibleOodle();
            _cacheInitialized = true;
            return _cachedResolved;
        }
    }

    private static nint Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!libraryName.StartsWith("oo2core", StringComparison.OrdinalIgnoreCase))
        {
            return nint.Zero;
        }

        ResolvedOodleInfo? resolved = ResolveAvailable();
        if (resolved != null && TryLoadCompatible(resolved.Path, out nint handle))
        {
            return handle;
        }

        if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out nint fallback))
        {
            if (HasAllRequiredExports(fallback))
            {
                return fallback;
            }
            NativeLibrary.Free(fallback);
        }

        throw new DllNotFoundException(
            "未找到兼容的 64 位 Oodle 压缩库（oo2core_8_win64.dll / oo2core_9_win64.dll）。" +
            "程序已自动扫描程序目录及本机 Steam / Epic / WeGame 等游戏库但未发现可用文件。" +
            "请自行将 64 位 oo2core_8_win64.dll 或 oo2core_9_win64.dll 放入程序同级目录。");
    }

    private static ResolvedOodleInfo? DiscoverCompatibleOodle()
    {
        HashSet<string> visitedDirs = new(StringComparer.OrdinalIgnoreCase);

        ResolvedOodleInfo? fromCustom = TryResolveExplicitPath(_customDllPath, "自定义路径");
        if (fromCustom != null) return fromCustom;

        ResolvedOodleInfo? fromEnv = TryResolveExplicitPath(
            Environment.GetEnvironmentVariable("POE2_OO2CORE_PATH"),
            "环境变量 POE2_OO2CORE_PATH");
        if (fromEnv != null) return fromEnv;

        ResolvedOodleInfo? fromBaseDir = TryResolveDirectDirectory(AppContext.BaseDirectory, "程序目录", visitedDirs);
        if (fromBaseDir != null) return fromBaseDir;

        ResolvedOodleInfo? fromCurDir = TryResolveDirectDirectory(Environment.CurrentDirectory, "当前目录", visitedDirs);
        if (fromCurDir != null) return fromCurDir;

        Stopwatch budget = Stopwatch.StartNew();

        if (OperatingSystem.IsWindows())
        {
            foreach (string steamLib in GamePathDetector.GetSteamLibraryRoots())
            {
                string commonDir = Path.Combine(steamLib, "steamapps", "common");
                string? hit = SearchInDirectoryTree(commonDir, maxDepth: 5, budget, ExternalScanBudgetMs, visitedDirs);
                if (hit != null) return new ResolvedOodleInfo(hit, "Steam 游戏库");
                if (budget.ElapsedMilliseconds >= ExternalScanBudgetMs) return null;
            }

            foreach (string epicDir in GetEpicInstallDirectories())
            {
                string? hit = SearchInDirectoryTree(epicDir, maxDepth: 5, budget, ExternalScanBudgetMs, visitedDirs);
                if (hit != null) return new ResolvedOodleInfo(hit, "Epic 游戏库");
                if (budget.ElapsedMilliseconds >= ExternalScanBudgetMs) return null;
            }

            foreach (string gggDir in GetGggInstallDirectories())
            {
                string? hit = SearchInDirectoryTree(gggDir, maxDepth: 3, budget, ExternalScanBudgetMs, visitedDirs);
                if (hit != null) return new ResolvedOodleInfo(hit, "GGG 游戏目录");
                if (budget.ElapsedMilliseconds >= ExternalScanBudgetMs) return null;
            }

            foreach (string wgDir in GetWeGameAppDirectories())
            {
                string? hit = SearchInDirectoryTree(wgDir, maxDepth: 5, budget, ExternalScanBudgetMs, visitedDirs);
                if (hit != null) return new ResolvedOodleInfo(hit, "WeGame 游戏库");
                if (budget.ElapsedMilliseconds >= ExternalScanBudgetMs) return null;
            }
        }

        foreach (string gameRoot in GetCommonFixedDriveGameRoots())
        {
            string? hit = SearchInDirectoryTree(gameRoot, maxDepth: 4, budget, ExternalScanBudgetMs, visitedDirs);
            if (hit != null) return new ResolvedOodleInfo(hit, "本机游戏目录");
            if (budget.ElapsedMilliseconds >= ExternalScanBudgetMs) return null;
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (string appDir in GetUninstallInstallDirectories())
            {
                string? hit = SearchInDirectoryTree(appDir, maxDepth: 3, budget, ExternalScanBudgetMs, visitedDirs);
                if (hit != null) return new ResolvedOodleInfo(hit, "本机已安装软件");
                if (budget.ElapsedMilliseconds >= ExternalScanBudgetMs) return null;
            }
        }

        return null;
    }

    private static ResolvedOodleInfo? TryResolveExplicitPath(string? rawPath, string sourceLabel)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        string trimmed = rawPath.Trim().Trim('"');
        if (File.Exists(trimmed))
        {
            string full = Path.GetFullPath(trimmed);
            return ValidateDll(full) ? new ResolvedOodleInfo(full, sourceLabel) : null;
        }

        if (Directory.Exists(trimmed))
        {
            string? found = FindBestInSingleDirectory(trimmed);
            if (found != null)
            {
                return new ResolvedOodleInfo(found, sourceLabel);
            }
        }

        return null;
    }

    private static ResolvedOodleInfo? TryResolveDirectDirectory(
        string dir,
        string sourceLabel,
        HashSet<string> visitedDirs)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return null;
        }

        string fullDir;
        try
        {
            fullDir = Path.GetFullPath(dir).TrimEnd('\\', '/');
        }
        catch
        {
            return null;
        }

        visitedDirs.Add(fullDir);
        string? found = FindBestInSingleDirectory(fullDir);
        return found != null ? new ResolvedOodleInfo(found, sourceLabel) : null;
    }

    internal static string? SearchInDirectoryTree(
        string rootDir,
        int maxDepth,
        Stopwatch budget,
        int maxBudgetMs,
        HashSet<string> visitedDirs)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
        {
            return null;
        }

        string normalizedRoot;
        try
        {
            normalizedRoot = Path.GetFullPath(rootDir).TrimEnd('\\', '/');
        }
        catch
        {
            return null;
        }

        Queue<(string Dir, int Depth)> queue = new();
        queue.Enqueue((normalizedRoot, 0));

        while (queue.Count > 0)
        {
            if (budget.ElapsedMilliseconds >= maxBudgetMs)
            {
                return null;
            }

            (string currentDir, int depth) = queue.Dequeue();
            if (!visitedDirs.Add(currentDir))
            {
                continue;
            }

            string? hit = FindBestInSingleDirectory(currentDir);
            if (hit != null)
            {
                return hit;
            }

            if (depth >= maxDepth)
            {
                continue;
            }

            List<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(currentDir).ToList();
            }
            catch
            {
                continue;
            }

            List<string> prioritized = [];
            List<string> normal = [];

            foreach (string sub in subDirs)
            {
                string name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name) || SkipDirectoryNames.Contains(name))
                {
                    continue;
                }

                try
                {
                    FileAttributes attrs = File.GetAttributes(sub);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                }
                catch
                {
                    continue;
                }

                if (IsPrioritySubdirectory(name))
                {
                    prioritized.Add(sub);
                }
                else
                {
                    normal.Add(sub);
                }
            }

            foreach (string sub in prioritized)
            {
                queue.Enqueue((sub, depth + 1));
            }
            foreach (string sub in normal)
            {
                queue.Enqueue((sub, depth + 1));
            }
        }

        return null;
    }

    internal static string? FindBestInSingleDirectory(string dir)
    {
        List<string> candidates = [];
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir, "oo2*.dll"))
            {
                string name = Path.GetFileName(file);
                if (IsCompatibleFileName(name))
                {
                    candidates.Add(file);
                }
            }
        }
        catch
        {
            return null;
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        candidates.Sort((a, b) => GetFileNamePriority(Path.GetFileName(b))
            .CompareTo(GetFileNamePriority(Path.GetFileName(a))));

        foreach (string candidate in candidates)
        {
            if (ValidateDll(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    internal static bool IsCompatibleFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || !fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool isCore = fileName.StartsWith("oo2core", StringComparison.OrdinalIgnoreCase);
        bool isExt = fileName.StartsWith("oo2ext", StringComparison.OrdinalIgnoreCase);
        if (!isCore && !isExt)
        {
            return false;
        }

        if (fileName.Contains("win32", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("x86", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Match m = OodleMajorVersionRegex().Match(fileName);
        if (m.Success && int.TryParse(m.Groups[1].Value, out int majorVersion))
        {
            return majorVersion >= 8;
        }

        return isCore;
    }

    internal static int GetFileNamePriority(string fileName)
    {
        if (string.Equals(fileName, "oo2core.dll", StringComparison.OrdinalIgnoreCase))
        {
            return 1000;
        }

        bool isCore = fileName.StartsWith("oo2core", StringComparison.OrdinalIgnoreCase);
        int baseScore = isCore ? 500 : 200;

        Match m = OodleMajorVersionRegex().Match(fileName);
        if (m.Success && int.TryParse(m.Groups[1].Value, out int majorVersion))
        {
            baseScore += Math.Min(majorVersion, 30) * 10;
        }

        if (fileName.Contains("win64", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("x64", StringComparison.OrdinalIgnoreCase))
        {
            baseScore += 5;
        }

        return baseScore;
    }

    internal static bool IsPe64BitImage(string filePath)
    {
        try
        {
            using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 64)
            {
                return false;
            }

            Span<byte> dosHeader = stackalloc byte[64];
            if (fs.Read(dosHeader) != 64 || dosHeader[0] != (byte)'M' || dosHeader[1] != (byte)'Z')
            {
                return false;
            }

            int peOffset = BinaryPrimitives.ReadInt32LittleEndian(dosHeader[60..64]);
            if (peOffset < 64 || peOffset > fs.Length - 6)
            {
                return false;
            }

            fs.Seek(peOffset, SeekOrigin.Begin);
            Span<byte> peHeader = stackalloc byte[6];
            if (fs.Read(peHeader) != 6)
            {
                return false;
            }

            if (peHeader[0] != (byte)'P' || peHeader[1] != (byte)'E' || peHeader[2] != 0 || peHeader[3] != 0)
            {
                return false;
            }

            ushort machine = BinaryPrimitives.ReadUInt16LittleEndian(peHeader[4..6]);
            return machine == 0x8664;
        }
        catch
        {
            return false;
        }
    }

    internal static bool ValidateDll(string dllPath)
    {
        if (!TryLoadCompatible(dllPath, out nint handle))
        {
            return false;
        }

        NativeLibrary.Free(handle);
        return true;
    }

    private static bool TryLoadCompatible(string dllPath, out nint handle)
    {
        handle = nint.Zero;
        if (!File.Exists(dllPath) || !IsPe64BitImage(dllPath))
        {
            return false;
        }

        if (!NativeLibrary.TryLoad(dllPath, out nint loaded))
        {
            return false;
        }

        if (!HasAllRequiredExports(loaded))
        {
            NativeLibrary.Free(loaded);
            return false;
        }

        handle = loaded;
        return true;
    }

    private static bool HasAllRequiredExports(nint libraryHandle)
    {
        foreach (string exportName in RequiredExports)
        {
            if (!NativeLibrary.TryGetExport(libraryHandle, exportName, out _))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsPrioritySubdirectory(string folderName)
        => folderName.Equals("bin", StringComparison.OrdinalIgnoreCase)
            || folderName.Equals("binaries", StringComparison.OrdinalIgnoreCase)
            || folderName.Equals("win64", StringComparison.OrdinalIgnoreCase)
            || folderName.Equals("x64", StringComparison.OrdinalIgnoreCase)
            || folderName.Equals("engine", StringComparison.OrdinalIgnoreCase)
            || folderName.Equals("game", StringComparison.OrdinalIgnoreCase)
            || folderName.Equals("thirdparty", StringComparison.OrdinalIgnoreCase)
            || folderName.Equals("oodle", StringComparison.OrdinalIgnoreCase);

    internal static List<string> ParseEpicLauncherInstalledPaths(string json)
    {
        List<string> result = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("InstallationList", out JsonElement list)
                || list.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (JsonElement item in list.EnumerateArray())
            {
                if (item.TryGetProperty("InstallLocation", out JsonElement locProp)
                    && locProp.ValueKind == JsonValueKind.String)
                {
                    string? loc = locProp.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(loc) && seen.Add(loc))
                    {
                        result.Add(loc);
                    }
                }
            }
        }
        catch
        {
        }

        return result;
    }

    internal static string? ParseEpicManifestInstallLocation(string json)
        => ParseJsonStringProperty(json, "InstallLocation");

    internal static string? ParseEpicManifestDisplayName(string json)
        => ParseJsonStringProperty(json, "DisplayName");

    private static string? ParseJsonStringProperty(string json, string propertyName)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty(propertyName, out JsonElement prop)
                && prop.ValueKind == JsonValueKind.String)
            {
                string? val = prop.GetString()?.Trim();
                return string.IsNullOrWhiteSpace(val) ? null : val;
            }
        }
        catch
        {
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    private static List<string> GetEpicInstallDirectories()
    {
        List<string> dirs = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void AddIfValid(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
            try
            {
                string full = Path.GetFullPath(path).TrimEnd('\\', '/');
                if (seen.Add(full))
                {
                    dirs.Add(full);
                }
            }
            catch
            {
            }
        }

        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrWhiteSpace(programData))
        {
            return dirs;
        }

        string installedDat = Path.Combine(programData, "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat");
        if (File.Exists(installedDat))
        {
            try
            {
                foreach (string loc in ParseEpicLauncherInstalledPaths(File.ReadAllText(installedDat)))
                {
                    AddIfValid(loc);
                }
            }
            catch
            {
            }
        }

        string manifestsDir = Path.Combine(programData, "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (Directory.Exists(manifestsDir))
        {
            try
            {
                foreach (string itemFile in Directory.EnumerateFiles(manifestsDir, "*.item"))
                {
                    try
                    {
                        AddIfValid(ParseEpicManifestInstallLocation(File.ReadAllText(itemFile)));
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        return dirs;
    }

    [SupportedOSPlatform("windows")]
    private static List<string> GetGggInstallDirectories()
    {
        List<string> dirs = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        (RegistryKey Hive, string SubKey)[] keys =
        [
            (Registry.CurrentUser, @"Software\GrindingGearGames\Path of Exile 2"),
            (Registry.LocalMachine, @"SOFTWARE\GrindingGearGames\Path of Exile 2"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\GrindingGearGames\Path of Exile 2"),
            (Registry.CurrentUser, @"Software\GrindingGearGames\Path of Exile"),
            (Registry.LocalMachine, @"SOFTWARE\GrindingGearGames\Path of Exile"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\GrindingGearGames\Path of Exile")
        ];

        foreach ((RegistryKey hive, string subKey) in keys)
        {
            try
            {
                using RegistryKey? key = hive.OpenSubKey(subKey);
                string? installLoc = key?.GetValue("InstallLocation") as string;
                if (string.IsNullOrWhiteSpace(installLoc) || !Directory.Exists(installLoc)) continue;
                string full = Path.GetFullPath(installLoc).TrimEnd('\\', '/');
                if (seen.Add(full))
                {
                    dirs.Add(full);
                }
            }
            catch
            {
            }
        }

        return dirs;
    }

    [SupportedOSPlatform("windows")]
    private static List<string> GetWeGameAppDirectories()
    {
        List<string> dirs = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void TryAddWeGameRoot(string rootDrive)
        {
            string[] candidates =
            [
                Path.Combine(rootDrive, "WeGameApps", "rail_apps"),
                Path.Combine(rootDrive, "WeGameApps")
            ];
            foreach (string c in candidates)
            {
                if (!Directory.Exists(c)) continue;
                string full = Path.GetFullPath(c).TrimEnd('\\', '/');
                if (seen.Add(full))
                {
                    dirs.Add(full);
                }
            }
        }

        (RegistryKey Hive, string SubKey)[] wgKeys =
        [
            (Registry.CurrentUser, @"Software\Tencent\WeGame"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Tencent\WeGame"),
            (Registry.LocalMachine, @"SOFTWARE\Tencent\WeGame")
        ];

        foreach ((RegistryKey hive, string subKey) in wgKeys)
        {
            try
            {
                using RegistryKey? key = hive.OpenSubKey(subKey);
                string? wgPath = key?.GetValue("InstallPath") as string;
                if (string.IsNullOrWhiteSpace(wgPath)) continue;
                string? rootDrive = Path.GetPathRoot(wgPath);
                if (!string.IsNullOrEmpty(rootDrive))
                {
                    TryAddWeGameRoot(rootDrive);
                }
            }
            catch
            {
            }
        }

        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;
                TryAddWeGameRoot(drive.RootDirectory.FullName);
            }
        }
        catch
        {
        }

        return dirs;
    }

    private static List<string> GetCommonFixedDriveGameRoots()
    {
        string[] relativeRoots =
        [
            @"SteamLibrary\steamapps\common",
            @"Steam\steamapps\common",
            @"Program Files (x86)\Steam\steamapps\common",
            @"Program Files\Epic Games",
            @"Epic Games",
            @"XboxGames",
            @"GOG Games",
            @"Riot Games",
            @"Ubisoft Game Launcher\games",
            @"Games",
            @"Game"
        ];

        List<string> dirs = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;
                string root = drive.RootDirectory.FullName;
                foreach (string rel in relativeRoots)
                {
                    string candidate = Path.Combine(root, rel);
                    if (!Directory.Exists(candidate)) continue;
                    string full = Path.GetFullPath(candidate).TrimEnd('\\', '/');
                    if (seen.Add(full))
                    {
                        dirs.Add(full);
                    }
                }
            }
        }
        catch
        {
        }

        return dirs;
    }

    [SupportedOSPlatform("windows")]
    private static List<string> GetUninstallInstallDirectories()
    {
        (RegistryKey Hive, string SubKey)[] roots =
        [
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall")
        ];

        List<string> dirs = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach ((RegistryKey hive, string subKey) in roots)
        {
            try
            {
                using RegistryKey? uninstallRoot = hive.OpenSubKey(subKey);
                if (uninstallRoot == null) continue;

                foreach (string childName in uninstallRoot.GetSubKeyNames())
                {
                    try
                    {
                        using RegistryKey? appKey = uninstallRoot.OpenSubKey(childName);
                        if (appKey == null) continue;

                        string? loc = appKey.GetValue("InstallLocation") as string;
                        if (string.IsNullOrWhiteSpace(loc)) continue;
                        loc = loc.Trim().Trim('"');
                        if (!Directory.Exists(loc)) continue;

                        string full = Path.GetFullPath(loc).TrimEnd('\\', '/');
                        if (!IsSafeAppScanDirectory(full)) continue;

                        if (seen.Add(full))
                        {
                            dirs.Add(full);
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        return dirs;
    }

    private static bool IsSafeAppScanDirectory(string fullDir)
    {
        string? root = Path.GetPathRoot(fullDir)?.TrimEnd('\\', '/');
        if (string.Equals(fullDir, root, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string lowerWithTrailing = fullDir.ToLowerInvariant() + "\\";
        foreach (string kw in SkipUninstallPathKeywords)
        {
            if (lowerWithTrailing.Contains(kw, StringComparison.Ordinal))
            {
                return false;
            }
        }

        string name = Path.GetFileName(fullDir);
        if (name.Equals("Program Files", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Program Files (x86)", StringComparison.OrdinalIgnoreCase)
            || name.Equals("ProgramData", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Users", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Windows", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    [GeneratedRegex(@"^oo2(?:core|ext)_(\d+)_", RegexOptions.IgnoreCase)]
    private static partial Regex OodleMajorVersionRegex();
}
