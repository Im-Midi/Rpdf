using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Rpdf.Core.Updating;

public enum UpdateCheckStatus
{
    UpToDate = 0,
    UpdateAvailable = 1,
    NetworkUnreachable = 2
}

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string CurrentVersion,
    string? LatestVersion,
    string? DownloadUrl,
    long AssetSizeBytes,
    string? ReleaseNotes,
    string CheckedUrl,
    string? ErrorDetail);

public static class GitHubSelfUpdater
{
    public const string DefaultRepoSlug = "Im-Midi/Rpdf";

    public static string NormalizeRepoSlug(string? repoOrUrl)
    {
        if (string.IsNullOrWhiteSpace(repoOrUrl))
            return DefaultRepoSlug;

        string s = repoOrUrl.Trim();
        if (s.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            s = s["https://github.com/".Length..];
        else if (s.StartsWith("http://github.com/", StringComparison.OrdinalIgnoreCase))
            s = s["http://github.com/".Length..];

        s = s.Trim('/');
        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];

        string[] parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
            return $"{parts[0]}/{parts[1]}";

        return DefaultRepoSlug;
    }

    public static async Task<UpdateCheckResult> CheckLatestReleaseAsync(
        string? repoOrUrl,
        string currentVersion,
        HttpMessageHandler? customHandler = null,
        CancellationToken ct = default)
    {
        string slug = NormalizeRepoSlug(repoOrUrl);
        string webUrl = $"https://github.com/{slug}";
        string apiLatest = $"https://api.github.com/repos/{slug}/releases/latest";

        try
        {
            using var client = CreateClient(customHandler, TimeSpan.FromSeconds(8));
            using var resp = await client.GetAsync(apiLatest, ct).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                // Verify whether the GitHub repo itself is reachable (no published release yet)
                using var repoResp = await client.GetAsync($"https://api.github.com/repos/{slug}", ct).ConfigureAwait(false);
                if (repoResp.IsSuccessStatusCode)
                {
                    return new UpdateCheckResult(
                        UpdateCheckStatus.UpToDate,
                        currentVersion,
                        currentVersion,
                        null,
                        0,
                        null,
                        webUrl,
                        null);
                }

                return new UpdateCheckResult(
                    UpdateCheckStatus.NetworkUnreachable,
                    currentVersion,
                    null,
                    null,
                    0,
                    null,
                    webUrl,
                    $"HTTP {(int)repoResp.StatusCode}");
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.NetworkUnreachable,
                    currentVersion,
                    null,
                    null,
                    0,
                    null,
                    webUrl,
                    $"HTTP {(int)resp.StatusCode}");
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tagRaw = root.TryGetProperty("tag_name", out var tagProp) ? (tagProp.GetString() ?? string.Empty) : string.Empty;
            string latestVer = tagRaw.Trim().TrimStart('v', 'V');
            string? notes = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() : null;

            string? bestUrl = null;
            long bestSize = 0;

            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsProp.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var np) ? (np.GetString() ?? string.Empty) : string.Empty;
                    string url = asset.TryGetProperty("browser_download_url", out var up) ? (up.GetString() ?? string.Empty) : string.Empty;
                    long sz = asset.TryGetProperty("size", out var sp) && sp.TryGetInt64(out long sVal) ? sVal : 0;

                    if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(url))
                        continue;

                    if (name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                    {
                        bestUrl = url;
                        bestSize = sz;
                        break;
                    }

                    if (bestUrl == null)
                    {
                        bestUrl = url;
                        bestSize = sz;
                    }
                }
            }

            bool isNewer = IsNewerVersion(latestVer, currentVersion) && !string.IsNullOrWhiteSpace(bestUrl);
            return new UpdateCheckResult(
                isNewer ? UpdateCheckStatus.UpdateAvailable : UpdateCheckStatus.UpToDate,
                currentVersion,
                string.IsNullOrWhiteSpace(latestVer) ? currentVersion : latestVer,
                bestUrl,
                bestSize,
                notes,
                webUrl,
                null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.NetworkUnreachable,
                currentVersion,
                null,
                null,
                0,
                null,
                webUrl,
                ex.Message);
        }
    }

    public static async Task<string> DownloadInstallerAsync(
        string downloadUrl,
        string versionTag,
        IProgress<(long Downloaded, long? Total)>? progress = null,
        HttpMessageHandler? customHandler = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(downloadUrl))
            throw new ArgumentException("下载地址不能为空。", nameof(downloadUrl));

        string updateDir = Path.Combine(Path.GetTempPath(), "RpdfUpdates");
        Directory.CreateDirectory(updateDir);

        string safeVer = string.Concat((versionTag ?? "latest").Where(c => char.IsLetterOrDigit(c) || c == '.' || c == '_'));
        if (string.IsNullOrEmpty(safeVer)) safeVer = "latest";

        string partPath = Path.Combine(updateDir, $"RpdfSetup_{safeVer}.exe.part");
        string finalPath = Path.Combine(updateDir, $"RpdfSetup_{safeVer}.exe");

        try
        {
            using var client = CreateClient(customHandler, TimeSpan.FromMinutes(3));
            using var resp = await client.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException($"下载更新返回状态码 {(int)resp.StatusCode}");

            long? totalBytes = resp.Content.Headers.ContentLength;
            long downloaded = 0;

            await using (var remoteStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[65536];
                int read;
                while ((read = await remoteStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    downloaded += read;
                    progress?.Report((downloaded, totalBytes));
                }
            }

            var fi = new FileInfo(partPath);
            if (!fi.Exists || fi.Length < 1024)
                throw new HttpRequestException("下载的安装包大小异常。");

            await using (var verifyFs = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                int b0 = verifyFs.ReadByte();
                int b1 = verifyFs.ReadByte();
                if (b0 != 'M' || b1 != 'Z')
                    throw new HttpRequestException("下载内容不是有效的 Windows 安装包文件（可能遭遇网络页面拦截）。");
            }

            File.Move(partPath, finalPath, overwrite: true);
            return finalPath;
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            throw;
        }
    }

    public static bool IsNewerVersion(string? candidate, string? current)
    {
        var vCand = ParseVersion(candidate);
        var vCurr = ParseVersion(current);
        return vCand > vCurr;
    }

    private static Version ParseVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new Version(0, 0, 0, 0);

        string cleaned = raw.Trim().TrimStart('v', 'V');
        int dash = cleaned.IndexOf('-');
        if (dash >= 0) cleaned = cleaned[..dash];
        int plus = cleaned.IndexOf('+');
        if (plus >= 0) cleaned = cleaned[..plus];

        string[] parts = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int major = parts.Length > 0 && int.TryParse(parts[0], out int p0) ? p0 : 0;
        int minor = parts.Length > 1 && int.TryParse(parts[1], out int p1) ? p1 : 0;
        int build = parts.Length > 2 && int.TryParse(parts[2], out int p2) ? p2 : 0;
        int rev = parts.Length > 3 && int.TryParse(parts[3], out int p3) ? p3 : 0;
        return new Version(Math.Max(0, major), Math.Max(0, minor), Math.Max(0, build), Math.Max(0, rev));
    }

    private static HttpClient CreateClient(HttpMessageHandler? customHandler, TimeSpan timeout)
    {
        var client = customHandler != null
            ? new HttpClient(customHandler, disposeHandler: false)
            : new HttpClient();
        client.Timeout = timeout;
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Rpdf-Updater", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }
}
