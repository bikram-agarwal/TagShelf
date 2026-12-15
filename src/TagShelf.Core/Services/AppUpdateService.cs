using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace TagShelf.Core.Services;

/// <summary>
/// Checks GitHub Releases for newer TagShelf versions matching the running distribution variant
/// (Setup .exe, Portable .zip, or Lite .zip), downloads the matching asset with progress, and
/// verifies size and SHA-256 digest before handing off to the installer/swapper.
/// </summary>
public sealed class AppUpdateService : IDisposable
{
    public const string DefaultRepositoryOwner = "bikram-agarwal";
    public const string DefaultRepositoryName = "TagShelf";
    public const string LatestReleaseApiUrl = $"https://api.github.com/repos/{DefaultRepositoryOwner}/{DefaultRepositoryName}/releases/latest";
    public const string ReleasesPageUrl = $"https://github.com/{DefaultRepositoryOwner}/{DefaultRepositoryName}/releases";
    public const string RemoteChangelogRawUrl = $"https://raw.githubusercontent.com/{DefaultRepositoryOwner}/{DefaultRepositoryName}/main/docs/CHANGELOG.md";
    public const string RemoteChangelogPageUrl = $"https://github.com/{DefaultRepositoryOwner}/{DefaultRepositoryName}/blob/main/docs/CHANGELOG.md";

    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(15);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _latestReleaseApiUrl;

    public AppUpdateService(HttpClient? httpClient = null, string? latestReleaseApiUrl = null)
    {
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? CreateDefaultHttpClient();
        _latestReleaseApiUrl = string.IsNullOrWhiteSpace(latestReleaseApiUrl)
            ? LatestReleaseApiUrl
            : latestReleaseApiUrl;
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    public static bool TryParseSemVer(string? rawVersion, out Version normalizedVersion)
    {
        normalizedVersion = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            return false;
        }

        string trimmed = rawVersion.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }

        int suffixIndex = trimmed.IndexOfAny(['-', '+']);
        if (suffixIndex >= 0)
        {
            trimmed = trimmed[..suffixIndex];
        }

        string[] parts = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts.Length > 4)
        {
            return false;
        }

        if (!int.TryParse(parts[0], out int major) || major < 0 ||
            !int.TryParse(parts[1], out int minor) || minor < 0)
        {
            return false;
        }

        int patch = 0;
        if (parts.Length >= 3 && (!int.TryParse(parts[2], out patch) || patch < 0))
        {
            return false;
        }

        normalizedVersion = new Version(major, minor, patch);
        return true;
    }

    public static Version NormalizeVersion(Version? version)
    {
        if (version is null)
        {
            return new Version(0, 0, 0);
        }

        return new Version(
            Math.Max(0, version.Major),
            Math.Max(0, version.Minor),
            Math.Max(0, version.Build));
    }

    public static bool IsNewerVersion(Version remoteVersion, Version currentVersion)
    {
        return NormalizeVersion(remoteVersion) > NormalizeVersion(currentVersion);
    }

    public static string? GetExpectedAssetSuffix(AppDistributionVariant variant, Architecture architecture)
    {
        string? archSegment = architecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null
        };
        if (archSegment is null)
        {
            return null;
        }

        return variant switch
        {
            AppDistributionVariant.Setup => $"-win-{archSegment}-setup.exe",
            AppDistributionVariant.Portable => $"-win-{archSegment}-portable.zip",
            AppDistributionVariant.Lite => $"-win-{archSegment}-lite.zip",
            _ => null
        };
    }

    public static bool IsTrustedDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string host = uri.Host;
        return string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAutoCheckDue(string? lastCheckUtcIso, DateTimeOffset nowUtc, TimeSpan? interval = null)
    {
        TimeSpan effectiveInterval = interval ?? TimeSpan.FromHours(12);
        if (string.IsNullOrWhiteSpace(lastCheckUtcIso))
        {
            return true;
        }

        if (!DateTimeOffset.TryParse(
                lastCheckUtcIso,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset lastChecked))
        {
            return true;
        }

        return (nowUtc - lastChecked) >= effectiveInterval;
    }

    public static UpdateCheckResult ParseLatestReleaseJson(
        string json,
        Version currentVersion,
        AppDistributionVariant variant,
        Architecture architecture,
        string? etag = null)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;

            if (root.TryGetProperty("draft", out JsonElement draftProp) && draftProp.ValueKind == JsonValueKind.True)
            {
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, ETag: etag);
            }

            if (root.TryGetProperty("prerelease", out JsonElement prereleaseProp) && prereleaseProp.ValueKind == JsonValueKind.True)
            {
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, ETag: etag);
            }

            string tagName = root.TryGetProperty("tag_name", out JsonElement tagProp) && tagProp.ValueKind == JsonValueKind.String
                ? tagProp.GetString()?.Trim() ?? string.Empty
                : string.Empty;

            if (!TryParseSemVer(tagName, out Version remoteVersion))
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Error,
                    ETag: etag,
                    ErrorMessage: $"Unrecognized release tag '{tagName}'.");
            }

            string htmlUrl = root.TryGetProperty("html_url", out JsonElement htmlUrlProp) && htmlUrlProp.ValueKind == JsonValueKind.String
                ? htmlUrlProp.GetString() ?? ReleasesPageUrl
                : ReleasesPageUrl;

            string releaseNotes = root.TryGetProperty("body", out JsonElement bodyProp) && bodyProp.ValueKind == JsonValueKind.String
                ? bodyProp.GetString()?.Trim() ?? string.Empty
                : string.Empty;

            string versionText = $"{remoteVersion.Major}.{remoteVersion.Minor}.{remoteVersion.Build}";

            if (!IsNewerVersion(remoteVersion, currentVersion))
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.UpToDate,
                    Release: new UpdateReleaseInfo(
                        remoteVersion,
                        versionText,
                        tagName,
                        releaseNotes,
                        htmlUrl,
                        AssetName: null,
                        AssetDownloadUrl: null,
                        AssetSizeBytes: 0,
                        AssetSha256: null),
                    ETag: etag);
            }

            string? expectedSuffix = GetExpectedAssetSuffix(variant, architecture);
            if (expectedSuffix is null)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.NoMatchingAsset,
                    Release: new UpdateReleaseInfo(
                        remoteVersion,
                        versionText,
                        tagName,
                        releaseNotes,
                        htmlUrl,
                        AssetName: null,
                        AssetDownloadUrl: null,
                        AssetSizeBytes: 0,
                        AssetSha256: null),
                    ETag: etag);
            }

            if (root.TryGetProperty("assets", out JsonElement assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement asset in assetsProp.EnumerateArray())
                {
                    string assetName = asset.TryGetProperty("name", out JsonElement nameProp) && nameProp.ValueKind == JsonValueKind.String
                        ? nameProp.GetString() ?? string.Empty
                        : string.Empty;

                    if (!assetName.StartsWith("TagShelf-", StringComparison.OrdinalIgnoreCase) ||
                        !assetName.EndsWith(expectedSuffix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string downloadUrl = asset.TryGetProperty("browser_download_url", out JsonElement urlProp) && urlProp.ValueKind == JsonValueKind.String
                        ? urlProp.GetString() ?? string.Empty
                        : string.Empty;

                    if (!IsTrustedDownloadUrl(downloadUrl))
                    {
                        continue;
                    }

                    long sizeBytes = asset.TryGetProperty("size", out JsonElement sizeProp) && sizeProp.TryGetInt64(out long parsedSize)
                        ? Math.Max(0, parsedSize)
                        : 0;

                    string? sha256 = null;
                    if (asset.TryGetProperty("digest", out JsonElement digestProp) && digestProp.ValueKind == JsonValueKind.String)
                    {
                        string? rawDigest = digestProp.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(rawDigest) &&
                            rawDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        {
                            string candidate = rawDigest["sha256:".Length..].Trim().ToLowerInvariant();
                            if (candidate.Length == 64)
                            {
                                sha256 = candidate;
                            }
                        }
                    }

                    return new UpdateCheckResult(
                        UpdateCheckStatus.UpdateAvailable,
                        Release: new UpdateReleaseInfo(
                            remoteVersion,
                            versionText,
                            tagName,
                            releaseNotes,
                            htmlUrl,
                            assetName,
                            downloadUrl,
                            sizeBytes,
                            sha256),
                        ETag: etag);
                }
            }

            return new UpdateCheckResult(
                UpdateCheckStatus.NoMatchingAsset,
                Release: new UpdateReleaseInfo(
                    remoteVersion,
                    versionText,
                    tagName,
                    releaseNotes,
                    htmlUrl,
                    AssetName: null,
                    AssetDownloadUrl: null,
                    AssetSizeBytes: 0,
                    AssetSha256: null),
                ETag: etag);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.Error,
                ETag: etag,
                ErrorMessage: ex.Message);
        }
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(
        Version currentVersion,
        AppDistributionVariant variant,
        Architecture architecture,
        string? etag = null,
        CancellationToken cancellationToken = default)
    {
        Version normalizedCurrent = NormalizeVersion(currentVersion);
        string userAgentVersion = $"{normalizedCurrent.Major}.{normalizedCurrent.Minor}.{normalizedCurrent.Build}";

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(CheckTimeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _latestReleaseApiUrl);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("TagShelf", userAgentVersion));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            if (!string.IsNullOrWhiteSpace(etag) && EntityTagHeaderValue.TryParse(etag, out EntityTagHeaderValue? parsedEtag))
            {
                request.Headers.IfNoneMatch.Add(parsedEtag);
            }

            using HttpResponseMessage response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token).ConfigureAwait(false);

            string? responseEtag = response.Headers.ETag?.ToString();

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.UpToDate,
                    ETag: responseEtag ?? etag,
                    NotModified: true);
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // Repository has no published releases yet.
                return new UpdateCheckResult(
                    UpdateCheckStatus.UpToDate,
                    ETag: responseEtag);
            }

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Error,
                    ErrorMessage: $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})");
            }

            string payload = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            return ParseLatestReleaseJson(payload, normalizedCurrent, variant, architecture, responseEtag);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Error, ErrorMessage: "Timed out checking for updates.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Error, ErrorMessage: ex.Message);
        }
    }

    public async Task<(bool Success, string? Markdown, string? ErrorMessage)> FetchRemoteChangelogAsync(
        Version currentVersion,
        string? changelogUrl = null,
        CancellationToken cancellationToken = default)
    {
        string targetUrl = string.IsNullOrWhiteSpace(changelogUrl) ? RemoteChangelogRawUrl : changelogUrl;
        Version normalizedCurrent = NormalizeVersion(currentVersion);
        string userAgentVersion = $"{normalizedCurrent.Major}.{normalizedCurrent.Minor}.{normalizedCurrent.Build}";

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(CheckTimeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, targetUrl);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("TagShelf", userAgentVersion));
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

            using HttpResponseMessage response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return (false, null, $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})");
            }

            string markdown = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            return (true, markdown, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, null, "Timed out loading changelog.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    public async Task DownloadAndVerifyAssetAsync(
        UpdateReleaseInfo release,
        string destinationFilePath,
        Version currentVersion,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(release.AssetDownloadUrl) || !IsTrustedDownloadUrl(release.AssetDownloadUrl))
        {
            throw new InvalidOperationException("Release asset download URL is missing or untrusted.");
        }

        string? directory = Path.GetDirectoryName(destinationFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string partFilePath = destinationFilePath + ".part";
        Version normalizedCurrent = NormalizeVersion(currentVersion);
        string userAgentVersion = $"{normalizedCurrent.Major}.{normalizedCurrent.Minor}.{normalizedCurrent.Build}";

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(DownloadTimeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, release.AssetDownloadUrl);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("TagShelf", userAgentVersion));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));

            using HttpResponseMessage response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token).ConfigureAwait(false);

            response.EnsureSuccessStatusCode();

            long? totalBytes = response.Content.Headers.ContentLength ?? (release.AssetSizeBytes > 0 ? release.AssetSizeBytes : null);
            long totalRead = 0;

            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (Stream sourceStream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false))
            await using (var destinationStream = new FileStream(
                partFilePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long lastReportTicks = 0;
                progress?.Report(new UpdateDownloadProgress(0, totalBytes));

                int bytesRead;
                while ((bytesRead = await sourceStream.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false)) > 0)
                {
                    await destinationStream.WriteAsync(buffer.AsMemory(0, bytesRead), timeoutCts.Token).ConfigureAwait(false);
                    sha256.AppendData(buffer, 0, bytesRead);
                    totalRead += bytesRead;

                    long nowTicks = Environment.TickCount64;
                    if (nowTicks - lastReportTicks >= 100)
                    {
                        lastReportTicks = nowTicks;
                        progress?.Report(new UpdateDownloadProgress(totalRead, totalBytes));
                    }
                }

                await destinationStream.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
                progress?.Report(new UpdateDownloadProgress(totalRead, totalBytes ?? totalRead));
            }

            if (release.AssetSizeBytes > 0 && totalRead != release.AssetSizeBytes)
            {
                throw new IOException($"Downloaded size ({totalRead:N0} bytes) does not match expected size ({release.AssetSizeBytes:N0} bytes).");
            }

            if (totalRead == 0)
            {
                throw new IOException("Downloaded file is empty.");
            }

            if (!string.IsNullOrWhiteSpace(release.AssetSha256))
            {
                string actualHash = Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
                if (!string.Equals(actualHash, release.AssetSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException("Downloaded update failed SHA-256 integrity verification.");
                }
            }

            File.Move(partFilePath, destinationFilePath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(partFilePath))
                {
                    File.Delete(partFilePath);
                }
            }
            catch
            {
                // Ignore cleanup error on failure path.
            }

            throw;
        }
    }

    public static void ExtractZipSafely(string zipFilePath, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);
        string fullDestination = Path.GetFullPath(destinationDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        using ZipArchive archive = ZipFile.OpenRead(zipFilePath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string destinationPath = Path.GetFullPath(Path.Combine(destinationDirectory, entry.FullName));
            if (!destinationPath.StartsWith(fullDestination, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException($"Archive entry '{entry.FullName}' resolves outside the target directory.");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            string? parentDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            entry.ExtractToFile(destinationPath, overwrite: true);
        }
    }
}
