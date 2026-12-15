using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Poe2CnPatcher.Core.Source;

namespace Poe2CnPatcher.Core.Update;

public enum UpdateSourceKind
{
    Gitee = 0,
    GitHub = 1
}

public enum LocalPackZipStatus
{
    Unavailable = 0,
    Missing = 1,
    Outdated = 2,
    UpToDate = 3
}

public sealed record UpdateAssetInfo(
    string FileName,
    string DownloadUrl,
    long? ExpectedSize,
    string? ExpectedSha256);

public sealed record ReleaseProbeResult(
    UpdateSourceKind Source,
    string SourceName,
    bool Succeeded,
    long LatencyMs,
    string? TagName,
    Version? ParsedVersion,
    string? Title,
    string? ReleaseNotes,
    string? HtmlUrl,
    UpdateAssetInfo? ExeAsset,
    UpdateAssetInfo? PackZipAsset,
    string? ErrorMessage);

public sealed class UpdateCheckResult
{
    public required Version CurrentVersion { get; init; }
    public required IReadOnlyList<ReleaseProbeResult> ProbeResults { get; init; }
    public ReleaseProbeResult? PreferredRelease { get; init; }
    public required IReadOnlyList<ReleaseProbeResult> CandidateSources { get; init; }
    public string ReleaseNotes { get; init; } = string.Empty;

    public bool HasNewVersion =>
        PreferredRelease?.ParsedVersion != null
        && PreferredRelease.ParsedVersion > CurrentVersion;
}

public sealed record UpdateApplyResult(
    bool ExeUpdated,
    bool PackZipUpdated,
    bool PackZipSkippedUpToDate,
    string? UsedExeSource,
    string? UsedPackZipSource,
    string? UpdatedExePath,
    string? UpdatedPackZipPath);

public static partial class AppUpdater
{
    public const string ExeAssetFileName = "Poe2CnPatcher.exe";
    public const string PackZipAssetFileName = CnDataSource.DefaultSourcePackFileName;

    internal const string GiteeLatestApiUrl = "https://gitee.com/api/v5/repos/huskymeoww/poe2-cn-patcher/releases/latest";
    internal const string GitHubReleasesAtomUrl = "https://github.com/huskymeoww/Poe2CnPatcher/releases.atom";
    internal const string GitHubLatestApiUrl = "https://api.github.com/repos/huskymeoww/Poe2CnPatcher/releases/latest";
    internal const string GitHubDownloadBaseUrl = "https://github.com/huskymeoww/Poe2CnPatcher/releases/download/";
    internal const string GiteeReleaseBaseUrl = "https://gitee.com/huskymeoww/poe2-cn-patcher/releases/tag/";

    private const long MinValidExeBytes = 1024 * 1024;
    private const long MinValidZipBytes = 64 * 1024;

    public static Version GetCurrentVersion()
    {
        Version? v = typeof(AppUpdater).Assembly.GetName().Version;
        if (v == null)
        {
            return new Version(1, 0, 0);
        }

        return new Version(
            Math.Max(0, v.Major),
            Math.Max(0, v.Minor),
            Math.Max(0, v.Build));
    }

    public static bool TryParseTagVersion(string? tagName, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(tagName))
        {
            return false;
        }

        Match m = SemVerRegex().Match(tagName.Trim());
        if (!m.Success)
        {
            return false;
        }

        int major = int.Parse(m.Groups[1].Value);
        int minor = int.Parse(m.Groups[2].Value);
        int patch = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
        version = new Version(major, minor, patch);
        return true;
    }

    public static void CleanupStaleUpdateFiles(string baseDir, string? currentExePath)
    {
        List<string> candidates =
        [
            Path.Combine(baseDir, ExeAssetFileName + ".old"),
            Path.Combine(baseDir, ExeAssetFileName + ".update.tmp"),
            Path.Combine(baseDir, PackZipAssetFileName + ".update.tmp")
        ];

        if (!string.IsNullOrWhiteSpace(currentExePath))
        {
            candidates.Add(currentExePath + ".old");
            candidates.Add(currentExePath + ".update.tmp");
        }

        foreach (string path in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }
    }

    public static bool CanSelfReplaceExecutable(string? currentExePath)
    {
        if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath))
        {
            return false;
        }

        string fileName = Path.GetFileName(currentExePath);
        if (fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("testhost.exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }

    public static Task<UpdateCheckResult> CheckForUpdatesAsync(
        int timeoutSeconds = 6,
        CancellationToken cancellationToken = default)
        => CheckForUpdatesAsync(GetCurrentVersion(), timeoutSeconds, httpHandler: null, cancellationToken);

    internal static async Task<UpdateCheckResult> CheckForUpdatesAsync(
        Version currentVersion,
        int timeoutSeconds,
        HttpMessageHandler? httpHandler,
        CancellationToken cancellationToken = default)
    {
        using HttpClient http = CreateHttpClient(httpHandler);
        TimeSpan probeTimeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 2, 20));

        Task<ReleaseProbeResult> giteeTask = ProbeGiteeAsync(http, probeTimeout, cancellationToken);
        Task<ReleaseProbeResult> githubTask = ProbeGitHubAsync(http, probeTimeout, cancellationToken);

        ReleaseProbeResult[] rawResults = await Task.WhenAll(giteeTask, githubTask);
        return SelectBestRelease(currentVersion, rawResults);
    }

    internal static UpdateCheckResult SelectBestRelease(
        Version currentVersion,
        IReadOnlyList<ReleaseProbeResult> probeResults)
    {
        List<ReleaseProbeResult> valid = probeResults
            .Where(r => r.Succeeded && r.ParsedVersion != null)
            .ToList();

        if (valid.Count == 0)
        {
            return new UpdateCheckResult
            {
                CurrentVersion = currentVersion,
                ProbeResults = probeResults,
                PreferredRelease = null,
                CandidateSources = [],
                ReleaseNotes = string.Empty
            };
        }

        Version maxVersion = valid.Max(r => r.ParsedVersion!)!;
        List<ReleaseProbeResult> topCandidates = valid
            .Where(r => r.ParsedVersion == maxVersion)
            .OrderByDescending(r => (r.ExeAsset != null ? 1 : 0) + (r.PackZipAsset != null ? 1 : 0))
            .ThenBy(r => r.LatencyMs)
            .ToList();

        ReleaseProbeResult preferred = topCandidates[0];
        string notes = topCandidates
            .Select(c => c.ReleaseNotes?.Trim())
            .FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? string.Empty;

        return new UpdateCheckResult
        {
            CurrentVersion = currentVersion,
            ProbeResults = probeResults,
            PreferredRelease = preferred,
            CandidateSources = topCandidates,
            ReleaseNotes = notes
        };
    }

    public static Task<UpdateApplyResult> DownloadAndApplyUpdateAsync(
        UpdateCheckResult checkResult,
        string baseDir,
        string? currentExePath,
        bool updateExe = true,
        bool updatePackZip = true,
        bool forceRedownloadPackZip = false,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
        => DownloadAndApplyUpdateAsync(
            checkResult,
            baseDir,
            currentExePath,
            updateExe,
            updatePackZip,
            forceRedownloadPackZip,
            httpHandler: null,
            log,
            cancellationToken);

    internal static async Task<UpdateApplyResult> DownloadAndApplyUpdateAsync(
        UpdateCheckResult checkResult,
        string baseDir,
        string? currentExePath,
        bool updateExe,
        bool updatePackZip,
        bool forceRedownloadPackZip,
        HttpMessageHandler? httpHandler,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        if (checkResult.CandidateSources.Count == 0)
        {
            throw new InvalidOperationException("未找到可用的远程更新源。");
        }

        Action<string> writeLog = log ?? Console.WriteLine;
        IReadOnlyList<ReleaseProbeResult> orderedSources = checkResult.CandidateSources;

        if (orderedSources.Count > 1)
        {
            string summary = string.Join(" | ", orderedSources.Select(s => $"{s.SourceName} {s.LatencyMs}ms"));
            writeLog($"[更新] 优选下载源排序: {summary}（优先使用 {orderedSources[0].SourceName}）");
        }
        else
        {
            writeLog($"[更新] 使用下载源: {orderedSources[0].SourceName} ({orderedSources[0].LatencyMs}ms)");
        }

        using HttpClient http = CreateHttpClient(httpHandler);
        Directory.CreateDirectory(baseDir);

        string? stagedZipPath = null;
        string? usedZipSource = null;
        bool zipSkippedUpToDate = false;
        string? stagedExePath = null;
        string? usedExeSource = null;

        try
        {
            string targetZipPath = Path.Combine(baseDir, PackZipAssetFileName);
            if (updatePackZip && orderedSources.Any(s => s.PackZipAsset != null))
            {
                if (!forceRedownloadPackZip && await IsLocalPackZipUpToDateAsync(http, targetZipPath, orderedSources, cancellationToken))
                {
                    zipSkippedUpToDate = true;
                    double mb = new FileInfo(targetZipPath).Length / 1024.0 / 1024.0;
                    writeLog($"[跳过] 本地 {PackZipAssetFileName} ({mb:F2} MB) 与远端最新包体一致，无需重复下载。");
                }
                else
                {
                    string tmpZip = Path.Combine(baseDir, PackZipAssetFileName + ".update.tmp");
                    usedZipSource = await DownloadAssetWithFallbackAsync(
                        http,
                        orderedSources,
                        s => s.PackZipAsset,
                        tmpZip,
                        ValidateDownloadedPackZip,
                        writeLog,
                        cancellationToken);
                    stagedZipPath = tmpZip;
                }
            }

            bool canReplaceExe = updateExe && CanSelfReplaceExecutable(currentExePath);
            if (canReplaceExe && orderedSources.Any(s => s.ExeAsset != null))
            {
                string tmpExe = currentExePath! + ".update.tmp";
                usedExeSource = await DownloadAssetWithFallbackAsync(
                    http,
                    orderedSources,
                    s => s.ExeAsset,
                    tmpExe,
                    ValidateDownloadedExe,
                    writeLog,
                    cancellationToken);
                stagedExePath = tmpExe;
            }

            string? finalZipPath = null;
            if (stagedZipPath != null)
            {
                File.Move(stagedZipPath, targetZipPath, overwrite: true);
                stagedZipPath = null;
                finalZipPath = targetZipPath;
                writeLog($"[完成] 已更新汉化包 -> {finalZipPath}");

                string distZip = Path.Combine(baseDir, "dist", PackZipAssetFileName);
                if (File.Exists(distZip))
                {
                    File.Copy(finalZipPath, distZip, overwrite: true);
                    writeLog($"[完成] 已同步更新 -> {distZip}");
                }
            }

            string? finalExePath = null;
            if (stagedExePath != null && !string.IsNullOrWhiteSpace(currentExePath))
            {
                ReplaceRunningExecutableAtomically(currentExePath, stagedExePath);
                stagedExePath = null;
                finalExePath = currentExePath;
                writeLog($"[完成] 已更新程序本体 -> {finalExePath}");
            }

            return new UpdateApplyResult(
                ExeUpdated: finalExePath != null,
                PackZipUpdated: finalZipPath != null,
                PackZipSkippedUpToDate: zipSkippedUpToDate,
                UsedExeSource: usedExeSource,
                UsedPackZipSource: usedZipSource,
                UpdatedExePath: finalExePath,
                UpdatedPackZipPath: finalZipPath);
        }
        finally
        {
            TryDeleteFile(stagedZipPath);
            TryDeleteFile(stagedExePath);
        }
    }

    public static Task<LocalPackZipStatus> CheckLocalPackZipStatusAsync(
        UpdateCheckResult checkResult,
        string baseDir,
        CancellationToken cancellationToken = default)
        => CheckLocalPackZipStatusAsync(checkResult, baseDir, httpHandler: null, cancellationToken);

    internal static async Task<LocalPackZipStatus> CheckLocalPackZipStatusAsync(
        UpdateCheckResult checkResult,
        string baseDir,
        HttpMessageHandler? httpHandler,
        CancellationToken cancellationToken = default)
    {
        if (checkResult.CandidateSources.Count == 0 || !checkResult.CandidateSources.Any(s => s.PackZipAsset != null))
        {
            return LocalPackZipStatus.Unavailable;
        }

        string localZipPath = Path.Combine(baseDir, PackZipAssetFileName);
        if (!File.Exists(localZipPath))
        {
            return LocalPackZipStatus.Missing;
        }

        using HttpClient http = CreateHttpClient(httpHandler);
        bool upToDate = await IsLocalPackZipUpToDateAsync(http, localZipPath, checkResult.CandidateSources, cancellationToken);
        return upToDate ? LocalPackZipStatus.UpToDate : LocalPackZipStatus.Outdated;
    }

    internal static async Task<bool> IsLocalPackZipUpToDateAsync(
        HttpClient http,
        string localZipPath,
        IReadOnlyList<ReleaseProbeResult> sources,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(localZipPath))
        {
            return false;
        }

        FileInfo localInfo = new(localZipPath);
        if (localInfo.Length < MinValidZipBytes)
        {
            return false;
        }

        if (CnDataSource.ClassifyZip(localZipPath) != PackZipKind.CnSourcePack)
        {
            return false;
        }

        string? remoteSha = sources
            .Select(s => s.PackZipAsset?.ExpectedSha256)
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
        if (!string.IsNullOrWhiteSpace(remoteSha))
        {
            string expected = remoteSha.Trim();
            if (expected.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                expected = expected["sha256:".Length..].Trim();
            }
            if (expected.Length == 64)
            {
                using FileStream fs = File.OpenRead(localZipPath);
                string actual = Convert.ToHexString(SHA256.HashData(fs));
                return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
            }
        }

        long? remoteSize = sources
            .Select(s => s.PackZipAsset?.ExpectedSize)
            .FirstOrDefault(sz => sz.HasValue && sz.Value > 0);

        if (!remoteSize.HasValue)
        {
            foreach (ReleaseProbeResult src in sources)
            {
                string? url = src.PackZipAsset?.DownloadUrl;
                if (string.IsNullOrWhiteSpace(url)) continue;

                try
                {
                    using CancellationTokenSource headCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    headCts.CancelAfter(TimeSpan.FromSeconds(4));
                    using HttpRequestMessage headReq = new(HttpMethod.Head, url);
                    using HttpResponseMessage headResp = await http.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, headCts.Token);
                    if (headResp.IsSuccessStatusCode && headResp.Content.Headers.ContentLength is long len && len > MinValidZipBytes)
                    {
                        remoteSize = len;
                        break;
                    }
                }
                catch
                {
                }
            }
        }

        return remoteSize.HasValue && remoteSize.Value == localInfo.Length;
    }

    internal static void ReplaceRunningExecutableAtomically(string currentExePath, string stagedNewExePath)
    {
        string backupOldPath = currentExePath + ".old";
        TryDeleteFile(backupOldPath);

        File.Move(currentExePath, backupOldPath, overwrite: true);
        try
        {
            File.Move(stagedNewExePath, currentExePath, overwrite: true);
        }
        catch
        {
            try
            {
                if (!File.Exists(currentExePath) && File.Exists(backupOldPath))
                {
                    File.Move(backupOldPath, currentExePath, overwrite: true);
                }
            }
            catch
            {
            }
            throw;
        }
    }

    private static async Task<string> DownloadAssetWithFallbackAsync(
        HttpClient http,
        IReadOnlyList<ReleaseProbeResult> sources,
        Func<ReleaseProbeResult, UpdateAssetInfo?> assetSelector,
        string destinationTempPath,
        Action<string, UpdateAssetInfo> validator,
        Action<string> writeLog,
        CancellationToken cancellationToken)
    {
        List<string> errors = [];
        foreach (ReleaseProbeResult src in sources)
        {
            UpdateAssetInfo? asset = assetSelector(src);
            if (asset == null || string.IsNullOrWhiteSpace(asset.DownloadUrl))
            {
                continue;
            }

            TryDeleteFile(destinationTempPath);
            writeLog($"[下载] 正在从 {src.SourceName} 拉取 {asset.FileName} ...");
            try
            {
                await DownloadFileWithProgressAsync(http, asset.DownloadUrl, destinationTempPath, asset.FileName, asset.ExpectedSize, cancellationToken);
                validator(destinationTempPath, asset);
                return src.SourceName;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                TryDeleteFile(destinationTempPath);
                errors.Add($"{src.SourceName}: {ex.Message}");
                writeLog($"[提示] {src.SourceName} 下载 {asset.FileName} 失败 ({ex.Message})，尝试切换备用源...");
            }
        }

        throw new InvalidOperationException($"所有下载源均失败 ({string.Join(" ; ", errors)})");
    }

    private static async Task DownloadFileWithProgressAsync(
        HttpClient http,
        string url,
        string destPath,
        string displayName,
        long? fallbackExpectedSize,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource dlCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        dlCts.CancelAfter(TimeSpan.FromMinutes(5));

        using HttpRequestMessage req = new(HttpMethod.Get, url);
        using HttpResponseMessage resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, dlCts.Token);
        resp.EnsureSuccessStatusCode();

        long? totalBytes = resp.Content.Headers.ContentLength ?? fallbackExpectedSize;
        await using Stream netStream = await resp.Content.ReadAsStreamAsync(dlCts.Token);
        await using FileStream fileStream = new(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        byte[] buffer = new byte[81920];
        long downloaded = 0;
        Stopwatch sw = Stopwatch.StartNew();
        long lastReportMs = -500;
        bool isInteractive = !Console.IsOutputRedirected;

        while (true)
        {
            int read = await netStream.ReadAsync(buffer, dlCts.Token);
            if (read == 0) break;

            await fileStream.WriteAsync(buffer.AsMemory(0, read), dlCts.Token);
            downloaded += read;

            long elapsedMs = sw.ElapsedMilliseconds;
            if (isInteractive && elapsedMs - lastReportMs >= 250)
            {
                lastReportMs = elapsedMs;
                double mb = downloaded / 1024.0 / 1024.0;
                double speed = elapsedMs > 0 ? mb / (elapsedMs / 1000.0) : 0;
                if (totalBytes.HasValue && totalBytes.Value > 0)
                {
                    double pct = Math.Min(100.0, downloaded * 100.0 / totalBytes.Value);
                    double totalMb = totalBytes.Value / 1024.0 / 1024.0;
                    Console.Write($"\r  进度: {displayName} {pct,5:F1}% ({mb:F1}/{totalMb:F1} MB, {speed:F2} MB/s)   ");
                }
                else
                {
                    Console.Write($"\r  进度: {displayName} {mb:F1} MB ({speed:F2} MB/s)   ");
                }
            }
        }

        await fileStream.FlushAsync(dlCts.Token);
        sw.Stop();
        if (resp.Content.Headers.ContentLength.HasValue && downloaded != resp.Content.Headers.ContentLength.Value)
        {
            throw new IOException(
                $"下载中断不完整 (期望 {resp.Content.Headers.ContentLength.Value} bytes，实际接收 {downloaded} bytes)。");
        }

        if (isInteractive)
        {
            double mb = downloaded / 1024.0 / 1024.0;
            double speed = sw.Elapsed.TotalSeconds > 0 ? mb / sw.Elapsed.TotalSeconds : 0;
            Console.WriteLine($"\r  进度: {displayName} 100.0% ({mb:F2} MB, {speed:F2} MB/s)       ");
        }
    }

    internal static void ValidateDownloadedExe(string filePath, UpdateAssetInfo asset)
    {
        FileInfo info = new(filePath);
        if (!info.Exists || info.Length < MinValidExeBytes)
        {
            throw new InvalidDataException($"下载的 {asset.FileName} 体积异常 ({info.Length} bytes)，已中止替换。");
        }

        if (asset.ExpectedSize.HasValue && asset.ExpectedSize.Value > 0 && info.Length != asset.ExpectedSize.Value)
        {
            throw new InvalidDataException($"下载的 {asset.FileName} 大小不完整 (期望 {asset.ExpectedSize.Value}，实际 {info.Length})。");
        }

        byte[] magic = new byte[2];
        using (FileStream fs = File.OpenRead(filePath))
        {
            fs.ReadExactly(magic);
        }

        if (magic[0] != 0x4D || magic[1] != 0x5A)
        {
            throw new InvalidDataException($"下载的 {asset.FileName} 不是有效的 Windows 可执行文件（可能遭遇错误页跳转）。");
        }

        VerifyOptionalSha256(filePath, asset.ExpectedSha256, asset.FileName);
    }

    internal static void ValidateDownloadedPackZip(string filePath, UpdateAssetInfo asset)
    {
        FileInfo info = new(filePath);
        if (!info.Exists || info.Length < MinValidZipBytes)
        {
            throw new InvalidDataException($"下载的 {asset.FileName} 体积异常 ({info.Length} bytes)，已中止替换。");
        }

        if (asset.ExpectedSize.HasValue && asset.ExpectedSize.Value > 0 && info.Length != asset.ExpectedSize.Value)
        {
            throw new InvalidDataException($"下载的 {asset.FileName} 大小不完整 (期望 {asset.ExpectedSize.Value}，实际 {info.Length})。");
        }

        byte[] magic = new byte[4];
        using (FileStream fs = File.OpenRead(filePath))
        {
            fs.ReadExactly(magic);
        }

        if (magic[0] != 0x50 || magic[1] != 0x4B || magic[2] != 0x03 || magic[3] != 0x04)
        {
            throw new InvalidDataException($"下载的 {asset.FileName} 不是有效的 ZIP 压缩包。");
        }

        if (CnDataSource.ClassifyZip(filePath) != PackZipKind.CnSourcePack)
        {
            throw new InvalidDataException($"下载的 {asset.FileName} 结构校验未通过，不是有效的国服汉化包。");
        }

        VerifyOptionalSha256(filePath, asset.ExpectedSha256, asset.FileName);
    }

    private static void VerifyOptionalSha256(string filePath, string? expectedSha256, string fileName)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            return;
        }

        string expected = expectedSha256.Trim();
        if (expected.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            expected = expected["sha256:".Length..].Trim();
        }

        if (expected.Length != 64)
        {
            return;
        }

        using FileStream fs = File.OpenRead(filePath);
        string actual = Convert.ToHexString(SHA256.HashData(fs));
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"{fileName} SHA-256 校验失败 (期望 {expected[..12]}...，实际 {actual[..12]}...)。");
        }
    }

    private static async Task<ReleaseProbeResult> ProbeGiteeAsync(
        HttpClient http,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);

            using HttpRequestMessage req = new(HttpMethod.Get, GiteeLatestApiUrl);
            using HttpResponseMessage resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
            resp.EnsureSuccessStatusCode();

            string json = await resp.Content.ReadAsStringAsync(cts.Token);
            sw.Stop();
            return ParseReleaseJson(UpdateSourceKind.Gitee, "Gitee", json, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return FailedProbe(UpdateSourceKind.Gitee, "Gitee", sw.ElapsedMilliseconds, ex.Message);
        }
    }

    private static async Task<ReleaseProbeResult> ProbeGitHubAsync(
        HttpClient http,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);

            using HttpRequestMessage atomReq = new(HttpMethod.Get, GitHubReleasesAtomUrl);
            atomReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/atom+xml"));
            using HttpResponseMessage atomResp = await http.SendAsync(atomReq, HttpCompletionOption.ResponseContentRead, cts.Token);
            if (atomResp.IsSuccessStatusCode)
            {
                string xml = await atomResp.Content.ReadAsStringAsync(cts.Token);
                sw.Stop();
                ReleaseProbeResult atomResult = ParseGitHubReleasesAtom(xml, sw.ElapsedMilliseconds);
                if (atomResult.Succeeded)
                {
                    return atomResult;
                }
            }

            Stopwatch apiSw = Stopwatch.StartNew();
            using HttpRequestMessage apiReq = new(HttpMethod.Get, GitHubLatestApiUrl);
            apiReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using HttpResponseMessage apiResp = await http.SendAsync(apiReq, HttpCompletionOption.ResponseContentRead, cts.Token);
            apiResp.EnsureSuccessStatusCode();

            string json = await apiResp.Content.ReadAsStringAsync(cts.Token);
            apiSw.Stop();
            return ParseReleaseJson(UpdateSourceKind.GitHub, "GitHub", json, apiSw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return FailedProbe(UpdateSourceKind.GitHub, "GitHub", sw.ElapsedMilliseconds, ex.Message);
        }
    }

    internal static ReleaseProbeResult ParseReleaseJson(
        UpdateSourceKind source,
        string sourceName,
        string json,
        long latencyMs)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        string? tagName = ReadJsonString(root, "tag_name");
        if (!TryParseTagVersion(tagName, out Version? parsedVersion) || parsedVersion == null)
        {
            return FailedProbe(source, sourceName, latencyMs, $"无法解析版本号标签: {tagName}");
        }

        string? title = ReadJsonString(root, "name") ?? tagName;
        string? body = NormalizeReleaseNotes(ReadJsonString(root, "body"));
        string? htmlUrl = ReadJsonString(root, "html_url")
            ?? (source == UpdateSourceKind.Gitee ? GiteeReleaseBaseUrl + tagName : $"https://github.com/huskymeoww/Poe2CnPatcher/releases/tag/{tagName}");

        UpdateAssetInfo? exeAsset = null;
        UpdateAssetInfo? zipAsset = null;

        if (root.TryGetProperty("assets", out JsonElement assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in assetsEl.EnumerateArray())
            {
                string? name = ReadJsonString(item, "name");
                string? url = ReadJsonString(item, "browser_download_url");
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                long? size = null;
                if (item.TryGetProperty("size", out JsonElement sizeEl) && sizeEl.ValueKind == JsonValueKind.Number && sizeEl.TryGetInt64(out long sVal) && sVal > 0)
                {
                    size = sVal;
                }

                string? digest = ReadJsonString(item, "digest");
                UpdateAssetInfo info = new(name, url, size, digest);

                if (name.Equals(ExeAssetFileName, StringComparison.OrdinalIgnoreCase))
                {
                    exeAsset = info;
                }
                else if (name.Equals(PackZipAssetFileName, StringComparison.OrdinalIgnoreCase))
                {
                    zipAsset = info;
                }
            }
        }

        return new ReleaseProbeResult(
            Source: source,
            SourceName: sourceName,
            Succeeded: true,
            LatencyMs: latencyMs,
            TagName: tagName,
            ParsedVersion: parsedVersion,
            Title: title,
            ReleaseNotes: body,
            HtmlUrl: htmlUrl,
            ExeAsset: exeAsset,
            PackZipAsset: zipAsset,
            ErrorMessage: null);
    }

    internal static ReleaseProbeResult ParseGitHubReleasesAtom(string atomXml, long latencyMs)
    {
        XDocument doc = XDocument.Parse(atomXml);
        XElement? root = doc.Root;
        if (root == null)
        {
            return FailedProbe(UpdateSourceKind.GitHub, "GitHub", latencyMs, "GitHub Atom 订阅源为空");
        }

        XNamespace ns = root.GetDefaultNamespace();
        XElement? firstEntry = root.Elements(ns + "entry").FirstOrDefault();
        if (firstEntry == null)
        {
            return FailedProbe(UpdateSourceKind.GitHub, "GitHub", latencyMs, "GitHub Atom 订阅源不包含发布条目");
        }

        string? href = firstEntry.Elements(ns + "link")
            .Select(e => e.Attribute("href")?.Value)
            .FirstOrDefault(h => !string.IsNullOrWhiteSpace(h));
        string? entryId = firstEntry.Element(ns + "id")?.Value;
        string? title = firstEntry.Element(ns + "title")?.Value?.Trim();

        string? tagName = null;
        if (!string.IsNullOrWhiteSpace(href))
        {
            Match m = GitHubTagUriRegex().Match(href);
            if (m.Success)
            {
                tagName = Uri.UnescapeDataString(m.Groups[1].Value);
            }
        }

        if (string.IsNullOrWhiteSpace(tagName) && !string.IsNullOrWhiteSpace(entryId))
        {
            int slash = entryId.LastIndexOf('/');
            if (slash >= 0 && slash + 1 < entryId.Length)
            {
                tagName = entryId[(slash + 1)..].Trim();
            }
        }

        if (!TryParseTagVersion(tagName, out Version? parsedVersion) || parsedVersion == null || string.IsNullOrWhiteSpace(tagName))
        {
            return FailedProbe(UpdateSourceKind.GitHub, "GitHub", latencyMs, $"无法从 Atom 条目解析版本号: {tagName}");
        }

        XElement? contentEl = firstEntry.Element(ns + "content");
        string notes = string.Empty;
        if (contentEl != null)
        {
            string rawContent = contentEl.Value;
            string? contentType = contentEl.Attribute("type")?.Value;
            notes = string.Equals(contentType, "html", StringComparison.OrdinalIgnoreCase)
                ? HtmlToPlainText(rawContent)
                : NormalizeReleaseNotes(rawContent);
        }

        string encodedTag = Uri.EscapeDataString(tagName);
        UpdateAssetInfo exeAsset = new(
            ExeAssetFileName,
            $"{GitHubDownloadBaseUrl}{encodedTag}/{ExeAssetFileName}",
            ExpectedSize: null,
            ExpectedSha256: null);
        UpdateAssetInfo zipAsset = new(
            PackZipAssetFileName,
            $"{GitHubDownloadBaseUrl}{encodedTag}/{PackZipAssetFileName}",
            ExpectedSize: null,
            ExpectedSha256: null);

        return new ReleaseProbeResult(
            Source: UpdateSourceKind.GitHub,
            SourceName: "GitHub",
            Succeeded: true,
            LatencyMs: latencyMs,
            TagName: tagName,
            ParsedVersion: parsedVersion,
            Title: string.IsNullOrWhiteSpace(title) ? $"Poe2CnPatcher {tagName}" : title,
            ReleaseNotes: notes,
            HtmlUrl: $"https://github.com/huskymeoww/Poe2CnPatcher/releases/tag/{encodedTag}",
            ExeAsset: exeAsset,
            PackZipAsset: zipAsset,
            ErrorMessage: null);
    }

    internal static string HtmlToPlainText(string htmlFragment)
    {
        if (string.IsNullOrWhiteSpace(htmlFragment))
        {
            return string.Empty;
        }

        string s = htmlFragment;
        s = HtmlBreakRegex().Replace(s, "\n");
        s = HtmlBlockEndRegex().Replace(s, "\n");
        s = HtmlListItemStartRegex().Replace(s, "- ");
        s = HtmlTagRegex().Replace(s, string.Empty);
        s = WebUtility.HtmlDecode(s);
        return NormalizeReleaseNotes(s);
    }

    private static string NormalizeReleaseNotes(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string normalized = raw.Replace("\r\n", "\n").Replace("\r", "\n");
        List<string> lines = [];
        foreach (string line in normalized.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 && (lines.Count == 0 || lines[^1].Length == 0))
            {
                continue;
            }
            lines.Add(trimmed);
        }

        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static HttpClient CreateHttpClient(HttpMessageHandler? httpHandler)
    {
        HttpClient http = httpHandler != null
            ? new HttpClient(httpHandler, disposeHandler: false)
            : new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            });

        http.Timeout = Timeout.InfiniteTimeSpan;
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"Poe2CnPatcher/{GetCurrentVersion()}");
        return http;
    }

    private static ReleaseProbeResult FailedProbe(UpdateSourceKind source, string name, long latencyMs, string error)
        => new(source, name, false, latencyMs, null, null, null, null, null, null, null, error);

    private static string? ReadJsonString(JsonElement obj, string propertyName)
        => obj.TryGetProperty(propertyName, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    [GeneratedRegex(@"^v?(\d+)\.(\d+)(?:\.(\d+))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SemVerRegex();

    [GeneratedRegex(@"/releases/tag/([^/?#]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GitHubTagUriRegex();

    [GeneratedRegex(@"<br\s*/?>\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlBreakRegex();

    [GeneratedRegex(@"</(?:p|div|li|h[1-6]|tr)>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlBlockEndRegex();

    [GeneratedRegex(@"<li[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlListItemStartRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();
}
