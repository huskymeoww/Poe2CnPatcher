using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Poe2CnPatcher.Core.Source;

namespace Poe2CnPatcher.Core;

public sealed record DetectedGamePath(
    string Path,
    string Kind,
    string DiscoverySource,
    bool IsStandaloneGgpk = false);

public sealed class GameDetectionResult
{
    public List<DetectedGamePath> InternationalClients { get; } = [];

    public List<DetectedGamePath> CnSources { get; } = [];

    public IEnumerable<DetectedGamePath> CnClientSources
        => CnSources.Where(c => !c.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

    public IEnumerable<DetectedGamePath> PortableCnPacks
        => CnSources.Where(c => c.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

    public DetectedGamePath? PrimaryCnClient
        => CnClientSources.FirstOrDefault();

    public DetectedGamePath? PrimaryInternationalClient
        => InternationalClients.FirstOrDefault();

    public DetectedGamePath? PrimaryInternationalGgpk
        => InternationalClients.FirstOrDefault(c => c.IsStandaloneGgpk);

    public DetectedGamePath? PrimaryInternationalNonGgpk
        => InternationalClients.FirstOrDefault(c => !c.IsStandaloneGgpk);

    public DetectedGamePath? PrimaryCnSource
        => CnSources.FirstOrDefault();
}

public static partial class GamePathDetector
{
    private static readonly string[] CnInstallNameKeywords =
    [
        "流放之路：降临",
        "流放之路:降临",
        "流放之路降临",
        "2002052"
    ];

    private static readonly string[] ExcludeHelperKeywords =
    [
        "助手",
        "helper",
        "overlay",
        "awakened",
        "exiled exchange",
        "pob"
    ];

    private static readonly string[] CnMarkerDirectories =
    [
        "WeGameLauncher",
        "rail_files",
        "TCLS",
        "AntiCheatExpert"
    ];

    public static GameDetectionResult DetectAll(string? appBaseDir = null)
    {
        GameDetectionResult result = new();
        HashSet<string> seenIntl = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> seenCn = new(StringComparer.OrdinalIgnoreCase);

        if (OperatingSystem.IsWindows())
        {
            DetectInternationalFromRegistry(result.InternationalClients, seenIntl);
            DetectCnFromRegistry(result.CnSources, seenCn);
            DetectSteamInternational(result.InternationalClients, seenIntl);
            DetectEpicInternational(result.InternationalClients, seenIntl);
        }

        DetectFromFixedDrives(result.InternationalClients, seenIntl, result.CnSources, seenCn);
        DetectPortableCnPacks(appBaseDir ?? AppContext.BaseDirectory, result.CnSources, seenCn);

        return result;
    }

    public static string? TryDetectInternationalClientPath()
        => DetectAll().PrimaryInternationalClient?.Path;

    public static string? TryDetectInternationalGgpkPath()
        => DetectAll().PrimaryInternationalGgpk?.Path;

    public static string? TryDetectCnSourcePath(string? appBaseDir = null)
        => DetectAll(appBaseDir).PrimaryCnSource?.Path;

    internal static string? ExtractDirectoryFromCommandOrIcon(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return null;
        }

        string trimmed = rawValue.Trim();
        string filePath;

        if (trimmed.StartsWith('"'))
        {
            int endQuote = trimmed.IndexOf('"', 1);
            if (endQuote <= 1) return null;
            filePath = trimmed[1..endQuote];
        }
        else
        {
            int commaIdx = trimmed.LastIndexOf(',');
            string withoutIconIdx = commaIdx > 0 && int.TryParse(trimmed[(commaIdx + 1)..].Trim(), out _)
                ? trimmed[..commaIdx].Trim()
                : trimmed;

            int exeIdx = withoutIconIdx.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            filePath = exeIdx > 0 ? withoutIconIdx[..(exeIdx + 4)] : withoutIconIdx;
        }

        if (filePath.StartsWith("MsiExec", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            return string.IsNullOrWhiteSpace(dir) ? null : Path.GetFullPath(dir);
        }
        catch
        {
            return null;
        }
    }

    internal static List<string> ParseSteamLibraryPaths(string vdfContent)
    {
        List<string> paths = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in SteamLibraryPathRegex().Matches(vdfContent))
        {
            string raw = m.Groups[1].Value.Replace(@"\\", @"\").Trim();
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (seen.Add(raw))
            {
                paths.Add(raw);
            }
        }

        return paths;
    }

    internal static (string ValidPath, string Kind)? ValidateCnClientDirectory(string dir)
    {
        if (!Directory.Exists(dir)) return null;

        string fullDir = Path.GetFullPath(dir).TrimEnd('\\', '/');

        if (File.Exists(Path.Combine(fullDir, "_.index.bin")))
        {
            string? parent = Path.GetDirectoryName(fullDir);
            if (!string.IsNullOrEmpty(parent) && IsLikelyCnClientRoot(parent))
            {
                return (parent, "WeGame 国服客户端 (Bundles2)");
            }
            return (fullDir, "国服 Bundles2 目录");
        }

        if (File.Exists(Path.Combine(fullDir, "Bundles2", "_.index.bin")))
        {
            string kind = HasCnMarkerDirectories(fullDir)
                ? "WeGame 国服客户端 (Bundles2)"
                : "国服客户端 (Bundles2)";
            return (fullDir, kind);
        }

        string ggpkPath = Path.Combine(fullDir, "Content.ggpk");
        if (File.Exists(ggpkPath))
        {
            return (ggpkPath, "国服客户端 (Content.ggpk)");
        }

        return null;
    }

    internal static string? ValidateInternationalGgpkDirectory(string dir)
    {
        if (!Directory.Exists(dir)) return null;
        string fullDir = Path.GetFullPath(dir).TrimEnd('\\', '/');
        if (HasCnMarkerDirectories(fullDir) || IsCnNamedFolder(Path.GetFileName(fullDir)))
        {
            return null;
        }

        string ggpk = Path.Combine(fullDir, "Content.ggpk");
        return File.Exists(ggpk) ? ggpk : null;
    }

    internal static string? ValidateInternationalBundlesDirectory(string dir)
    {
        if (!Directory.Exists(dir)) return null;
        string fullDir = Path.GetFullPath(dir).TrimEnd('\\', '/');
        if (HasCnMarkerDirectories(fullDir) || IsCnNamedFolder(Path.GetFileName(fullDir)))
        {
            return null;
        }

        if (File.Exists(Path.Combine(fullDir, "Content.ggpk")))
        {
            return null;
        }

        string indexPath = Path.Combine(fullDir, "Bundles2", "_.index.bin");
        return File.Exists(indexPath) ? fullDir : null;
    }

    internal static bool IsLikelyEpicPoe2Directory(string dir, string? displayName = null)
    {
        if (ValidateInternationalBundlesDirectory(dir) == null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(displayName)
            && (displayName.Contains("Path of Exile 2", StringComparison.OrdinalIgnoreCase)
                || displayName.Contains("PathOfExile2", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        string folderName = Path.GetFileName(Path.GetFullPath(dir).TrimEnd('\\', '/'));
        if (folderName.Contains("Path of Exile 2", StringComparison.OrdinalIgnoreCase)
            || folderName.Contains("PathOfExile2", StringComparison.OrdinalIgnoreCase)
            || folderName.Equals("POE2", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return File.Exists(Path.Combine(dir, "PathOfExile.exe"))
            || File.Exists(Path.Combine(dir, "PathOfExile_x64.exe"))
            || File.Exists(Path.Combine(dir, "PathOfExileEpic.exe"))
            || File.Exists(Path.Combine(dir, "PathOfExile_x64Epic.exe"))
            || File.Exists(Path.Combine(dir, "PathOfExileEGS.exe"))
            || File.Exists(Path.Combine(dir, "PathOfExile_x64EGS.exe"));
    }

    [SupportedOSPlatform("windows")]
    private static void DetectInternationalFromRegistry(List<DetectedGamePath> target, HashSet<string> seen)
    {
        (RegistryKey Hive, string SubKey)[] gggKeys =
        [
            (Registry.CurrentUser, @"Software\GrindingGearGames\Path of Exile 2"),
            (Registry.LocalMachine, @"SOFTWARE\GrindingGearGames\Path of Exile 2"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\GrindingGearGames\Path of Exile 2")
        ];

        foreach ((RegistryKey hive, string subKey) in gggKeys)
        {
            try
            {
                using RegistryKey? key = hive.OpenSubKey(subKey);
                string? installLoc = key?.GetValue("InstallLocation") as string;
                if (string.IsNullOrWhiteSpace(installLoc)) continue;

                string? ggpk = ValidateInternationalGgpkDirectory(installLoc);
                if (ggpk != null && seen.Add(ggpk))
                {
                    target.Add(new DetectedGamePath(ggpk, "GGG 官方独立客户端", "注册表", IsStandaloneGgpk: true));
                }
            }
            catch
            {
            }
        }

        foreach (string dir in EnumerateUninstallDirectories(isCnTarget: false))
        {
            string? ggpk = ValidateInternationalGgpkDirectory(dir);
            if (ggpk != null && seen.Add(ggpk))
            {
                target.Add(new DetectedGamePath(ggpk, "GGG 官方独立客户端", "卸载注册表", IsStandaloneGgpk: true));
                continue;
            }

            string? bundlesRoot = ValidateInternationalBundlesDirectory(dir);
            if (bundlesRoot != null && seen.Add(bundlesRoot))
            {
                string kind = ClassifyLooseInternationalClientKind(bundlesRoot);
                target.Add(new DetectedGamePath(bundlesRoot, kind, "卸载注册表", IsStandaloneGgpk: false));
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void DetectCnFromRegistry(List<DetectedGamePath> target, HashSet<string> seen)
    {
        foreach (string dir in EnumerateUninstallDirectories(isCnTarget: true))
        {
            var valid = ValidateCnClientDirectory(dir);
            if (valid != null && seen.Add(valid.Value.ValidPath))
            {
                target.Add(new DetectedGamePath(valid.Value.ValidPath, valid.Value.Kind, "注册表"));
            }
        }

        (RegistryKey Hive, string SubKey, string ValueName)[] weGameKeys =
        [
            (Registry.CurrentUser, @"Software\Tencent\WeGame", "InstallPath"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Tencent\WeGame", "InstallPath"),
            (Registry.LocalMachine, @"SOFTWARE\Tencent\WeGame", "InstallPath")
        ];

        foreach ((RegistryKey hive, string subKey, string valueName) in weGameKeys)
        {
            try
            {
                using RegistryKey? key = hive.OpenSubKey(subKey);
                string? wgPath = key?.GetValue(valueName) as string;
                if (string.IsNullOrWhiteSpace(wgPath)) continue;

                string? rootDrive = Path.GetPathRoot(wgPath);
                if (!string.IsNullOrEmpty(rootDrive))
                {
                    ScanWeGameAppsUnderRoot(Path.Combine(rootDrive, "WeGameApps"), "WeGame 注册表关联", target, seen);
                }
            }
            catch
            {
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<string> EnumerateUninstallDirectories(bool isCnTarget)
    {
        (RegistryKey Hive, string SubKey)[] roots =
        [
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall")
        ];

        List<string> dirs = [];
        HashSet<string> seenDirs = new(StringComparer.OrdinalIgnoreCase);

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

                        string displayName = appKey.GetValue("DisplayName") as string ?? string.Empty;
                        string combined = $"{childName} {displayName}";

                        if (ContainsAny(combined, ExcludeHelperKeywords))
                        {
                            continue;
                        }

                        bool matched = isCnTarget
                            ? ContainsAny(combined, CnInstallNameKeywords)
                            : displayName.Contains("Path of Exile 2", StringComparison.OrdinalIgnoreCase);

                        if (!matched) continue;

                        string?[] candidates =
                        [
                            appKey.GetValue("InstallLocation") as string,
                            ExtractDirectoryFromCommandOrIcon(appKey.GetValue("UninstallString") as string),
                            ExtractDirectoryFromCommandOrIcon(appKey.GetValue("DisplayIcon") as string)
                        ];

                        foreach (string? c in candidates)
                        {
                            if (!string.IsNullOrWhiteSpace(c) && Directory.Exists(c))
                            {
                                string full = Path.GetFullPath(c).TrimEnd('\\', '/');
                                if (seenDirs.Add(full))
                                {
                                    dirs.Add(full);
                                }
                            }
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

    [SupportedOSPlatform("windows")]
    internal static List<string> GetSteamLibraryRoots()
    {
        string? steamRoot = null;
        try
        {
            using RegistryKey? hkcu = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            steamRoot = hkcu?.GetValue("SteamPath") as string;
            if (string.IsNullOrWhiteSpace(steamRoot))
            {
                using RegistryKey? hklm = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
                steamRoot = hklm?.GetValue("InstallPath") as string;
            }
        }
        catch
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(steamRoot) || !Directory.Exists(steamRoot)) return [];

        List<string> libraries = [Path.GetFullPath(steamRoot)];
        string vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdfPath))
        {
            try
            {
                foreach (string lib in ParseSteamLibraryPaths(File.ReadAllText(vdfPath)))
                {
                    if (!libraries.Contains(lib, StringComparer.OrdinalIgnoreCase))
                    {
                        libraries.Add(lib);
                    }
                }
            }
            catch
            {
            }
        }

        return libraries;
    }

    [SupportedOSPlatform("windows")]
    private static void DetectSteamInternational(List<DetectedGamePath> target, HashSet<string> seen)
    {
        foreach (string lib in GetSteamLibraryRoots())
        {
            string steamPoe2Dir = Path.Combine(lib, "steamapps", "common", "Path of Exile 2");
            string? valid = ValidateInternationalBundlesDirectory(steamPoe2Dir);
            if (valid != null && seen.Add(valid))
            {
                target.Add(new DetectedGamePath(
                    valid,
                    "Steam 国际服客户端 (Bundles2 散包)",
                    "Steam 库扫描",
                    IsStandaloneGgpk: false));
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void DetectEpicInternational(List<DetectedGamePath> target, HashSet<string> seen)
    {
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrWhiteSpace(programData))
        {
            return;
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
                        string raw = File.ReadAllText(itemFile);
                        string? loc = OodleResolver.ParseEpicManifestInstallLocation(raw);
                        if (string.IsNullOrWhiteSpace(loc)) continue;
                        string? displayName = OodleResolver.ParseEpicManifestDisplayName(raw);
                        if (IsLikelyEpicPoe2Directory(loc, displayName))
                        {
                            string full = Path.GetFullPath(loc).TrimEnd('\\', '/');
                            if (seen.Add(full))
                            {
                                target.Add(new DetectedGamePath(
                                    full,
                                    "Epic 国际服客户端 (Bundles2 散包)",
                                    "Epic 清单扫描",
                                    IsStandaloneGgpk: false));
                            }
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

        string installedDat = Path.Combine(programData, "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat");
        if (File.Exists(installedDat))
        {
            try
            {
                foreach (string loc in OodleResolver.ParseEpicLauncherInstalledPaths(File.ReadAllText(installedDat)))
                {
                    if (IsLikelyEpicPoe2Directory(loc))
                    {
                        string full = Path.GetFullPath(loc).TrimEnd('\\', '/');
                        if (seen.Add(full))
                        {
                            target.Add(new DetectedGamePath(
                                full,
                                "Epic 国际服客户端 (Bundles2 散包)",
                                "Epic 库扫描",
                                IsStandaloneGgpk: false));
                        }
                    }
                }
            }
            catch
            {
            }
        }
    }

    private static string ClassifyLooseInternationalClientKind(string dir)
    {
        if (File.Exists(Path.Combine(dir, "PathOfExileSteam.exe"))
            || File.Exists(Path.Combine(dir, "PathOfExile_x64Steam.exe"))
            || dir.Contains("steamapps", StringComparison.OrdinalIgnoreCase))
        {
            return "Steam 国际服客户端 (Bundles2 散包)";
        }

        if (File.Exists(Path.Combine(dir, "PathOfExileEpic.exe"))
            || File.Exists(Path.Combine(dir, "PathOfExile_x64Epic.exe"))
            || File.Exists(Path.Combine(dir, "PathOfExileEGS.exe"))
            || dir.Contains("Epic", StringComparison.OrdinalIgnoreCase))
        {
            return "Epic 国际服客户端 (Bundles2 散包)";
        }

        return "国际服客户端 (Bundles2 散包)";
    }

    private static void DetectFromFixedDrives(
        List<DetectedGamePath> intlTarget,
        HashSet<string> seenIntl,
        List<DetectedGamePath> cnTarget,
        HashSet<string> seenCn)
    {
        string[] intlRelDirs =
        [
            "POE2",
            "Path of Exile 2",
            @"Program Files (x86)\Grinding Gear Games\Path of Exile 2",
            @"Program Files\Grinding Gear Games\Path of Exile 2",
            @"Games\Path of Exile 2",
            @"Games\POE2",
            @"Game\Path of Exile 2",
            @"Game\POE2"
        ];

        string[] intlLooseRelDirs =
        [
            @"SteamLibrary\steamapps\common\Path of Exile 2",
            @"Steam\steamapps\common\Path of Exile 2",
            @"Program Files (x86)\Steam\steamapps\common\Path of Exile 2",
            @"Program Files\Epic Games\pathofexile2",
            @"Program Files\Epic Games\Path of Exile 2",
            @"Epic Games\pathofexile2",
            @"Epic Games\Path of Exile 2",
            @"Games\pathofexile2",
            @"Games\Path of Exile 2",
            @"Game\pathofexile2",
            @"Game\Path of Exile 2"
        ];

        string[] weGameRoots =
        [
            "WeGameApps",
            @"Program Files\WeGameApps",
            @"Program Files (x86)\WeGameApps",
            @"Games\WeGameApps",
            @"Game\WeGameApps",
            @"Tencent\WeGameApps"
        ];

        string[] cnDirectRelDirs =
        [
            "流放之路：降临",
            "流放之路降临",
            @"Games\流放之路：降临",
            @"Games\流放之路降临",
            @"Game\流放之路：降临",
            @"Game\流放之路降临"
        ];

        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch
        {
            return;
        }

        foreach (DriveInfo drive in drives)
        {
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;
            string root = drive.RootDirectory.FullName;

            foreach (string rel in intlRelDirs)
            {
                string candidateDir = Path.Combine(root, rel);
                string? ggpk = ValidateInternationalGgpkDirectory(candidateDir);
                if (ggpk != null && seenIntl.Add(ggpk))
                {
                    intlTarget.Add(new DetectedGamePath(ggpk, "GGG 官方独立客户端", "磁盘常见路径", IsStandaloneGgpk: true));
                }
            }

            foreach (string rel in intlLooseRelDirs)
            {
                string candidateDir = Path.Combine(root, rel);
                string? looseRoot = ValidateInternationalBundlesDirectory(candidateDir);
                if (looseRoot != null && seenIntl.Add(looseRoot))
                {
                    intlTarget.Add(new DetectedGamePath(
                        looseRoot,
                        ClassifyLooseInternationalClientKind(looseRoot),
                        "磁盘常见路径",
                        IsStandaloneGgpk: false));
                }
            }

            foreach (string wgRel in weGameRoots)
            {
                ScanWeGameAppsUnderRoot(Path.Combine(root, wgRel), "磁盘 WeGameApps 扫描", cnTarget, seenCn);
            }

            foreach (string cnRel in cnDirectRelDirs)
            {
                var valid = ValidateCnClientDirectory(Path.Combine(root, cnRel));
                if (valid != null && seenCn.Add(valid.Value.ValidPath))
                {
                    cnTarget.Add(new DetectedGamePath(valid.Value.ValidPath, valid.Value.Kind, "磁盘常见路径"));
                }
            }
        }
    }

    private static void ScanWeGameAppsUnderRoot(
        string weGameAppsDir,
        string sourceLabel,
        List<DetectedGamePath> cnTarget,
        HashSet<string> seenCn)
    {
        if (!Directory.Exists(weGameAppsDir)) return;

        string[] searchParents = [Path.Combine(weGameAppsDir, "rail_apps"), weGameAppsDir];
        foreach (string parent in searchParents)
        {
            if (!Directory.Exists(parent)) continue;
            try
            {
                foreach (string subDir in Directory.EnumerateDirectories(parent))
                {
                    string folderName = Path.GetFileName(subDir);
                    if (ContainsAny(folderName, ExcludeHelperKeywords)) continue;
                    if (!IsCnNamedFolder(folderName)) continue;

                    var valid = ValidateCnClientDirectory(subDir);
                    if (valid != null && seenCn.Add(valid.Value.ValidPath))
                    {
                        cnTarget.Add(new DetectedGamePath(valid.Value.ValidPath, valid.Value.Kind, sourceLabel));
                    }
                }
            }
            catch
            {
            }
        }
    }

    private static void DetectPortableCnPacks(
        string appBaseDir,
        List<DetectedGamePath> cnTarget,
        HashSet<string> seenCn)
    {
        foreach (string pack in FindPortableCnPacks(appBaseDir))
        {
            if (seenCn.Add(pack))
            {
                string label = Path.GetFileName(pack);
                string time = File.GetLastWriteTime(pack).ToString("yyyy-MM-dd HH:mm");
                cnTarget.Add(new DetectedGamePath(pack, $"轻量国服数据包 ({label}, {time})", "程序同级/dist 目录"));
            }
        }
    }

    internal static List<string> FindPortableCnPacks(string appBaseDir, bool includeCurrentDirectory = true)
        => FindClassifiedZips(appBaseDir, k => k == PackZipKind.CnSourcePack, CnDataSource.DefaultSourcePackFileName, includeCurrentDirectory);

    internal static List<string> FindBuiltPatchZips(string appBaseDir, bool includeCurrentDirectory = true)
        => FindClassifiedZips(appBaseDir, k => k == PackZipKind.BuiltPatch, CnDataSource.DefaultSourcePackFileName, includeCurrentDirectory);

    internal static List<string> FindAllImportableZips(string appBaseDir, bool includeCurrentDirectory = true)
        => FindClassifiedZips(appBaseDir, k => k != PackZipKind.Unknown, CnDataSource.DefaultSourcePackFileName, includeCurrentDirectory);

    private static List<string> FindClassifiedZips(
        string appBaseDir,
        Func<PackZipKind, bool> kindFilter,
        string preferredFileName,
        bool includeCurrentDirectory)
    {
        List<string> rawDirs =
        [
            appBaseDir,
            Path.Combine(appBaseDir, "dist")
        ];
        if (includeCurrentDirectory)
        {
            rawDirs.Add(Environment.CurrentDirectory);
            rawDirs.Add(Path.Combine(Environment.CurrentDirectory, "dist"));
        }

        List<string> searchDirs = [];
        HashSet<string> seenDirs = new(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in rawDirs)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                string full = Path.GetFullPath(dir).TrimEnd('\\', '/');
                if (seenDirs.Add(full)) searchDirs.Add(full);
            }
            catch
            {
            }
        }

        string preferredStem = Path.GetFileNameWithoutExtension(preferredFileName);
        List<string> result = [];
        HashSet<string> seenFiles = new(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in searchDirs)
        {
            List<string> zips;
            try
            {
                zips = Directory.EnumerateFiles(dir, "*.zip", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(f => Path.GetFileName(f).Equals(preferredFileName, StringComparison.OrdinalIgnoreCase) ? 2
                        : Path.GetFileName(f).StartsWith(preferredStem, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                    .ThenByDescending(File.GetLastWriteTimeUtc)
                    .ToList();
            }
            catch
            {
                continue;
            }

            foreach (string zip in zips)
            {
                string fullZip = Path.GetFullPath(zip);
                if (seenFiles.Contains(fullZip)) continue;
                if (kindFilter(CnDataSource.ClassifyZip(fullZip)) && seenFiles.Add(fullZip))
                {
                    result.Add(fullZip);
                }
            }
        }

        return result;
    }

    private static bool IsLikelyCnClientRoot(string dir)
        => HasCnMarkerDirectories(dir) || IsCnNamedFolder(Path.GetFileName(dir));

    private static bool HasCnMarkerDirectories(string dir)
        => CnMarkerDirectories.Any(m => Directory.Exists(Path.Combine(dir, m)));

    private static bool IsCnNamedFolder(string folderName)
        => ContainsAny(folderName, CnInstallNameKeywords);

    private static bool ContainsAny(string text, string[] keywords)
    {
        foreach (string kw in keywords)
        {
            if (text.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex SteamLibraryPathRegex();
}
