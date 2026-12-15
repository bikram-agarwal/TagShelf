using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TagShelf.Core.Models;
using TagShelf.Core.Services;
using TagShelf.Core.Storage;
using Xunit;

namespace TagShelf.Core.Tests;

public sealed class AppUpdateServiceTests : IDisposable
{
    private readonly string _tempDir;

    public AppUpdateServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "TagShelf_UpdateTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static string SampleReleaseJson(string tagName = "v0.3.0", bool draft = false, bool prerelease = false) => $$"""
        {
          "tag_name": "{{tagName}}",
          "draft": {{draft.ToString().ToLowerInvariant()}},
          "prerelease": {{prerelease.ToString().ToLowerInvariant()}},
          "html_url": "https://github.com/bikram-agarwal/TagShelf/releases/tag/{{tagName}}",
          "body": "### What's New\n- Self-update support",
          "assets": [
            {
              "name": "TagShelf-{{tagName}}-win-x64-setup.exe",
              "size": 52428800,
              "digest": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
              "browser_download_url": "https://github.com/bikram-agarwal/TagShelf/releases/download/{{tagName}}/TagShelf-{{tagName}}-win-x64-setup.exe"
            },
            {
              "name": "TagShelf-{{tagName}}-win-x64-portable.zip",
              "size": 62914560,
              "digest": "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
              "browser_download_url": "https://github.com/bikram-agarwal/TagShelf/releases/download/{{tagName}}/TagShelf-{{tagName}}-win-x64-portable.zip"
            },
            {
              "name": "TagShelf-{{tagName}}-win-x64-lite.zip",
              "size": 12582912,
              "digest": "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
              "browser_download_url": "https://github.com/bikram-agarwal/TagShelf/releases/download/{{tagName}}/TagShelf-{{tagName}}-win-x64-lite.zip"
            }
          ]
        }
        """;

    [Theory]
    [InlineData("v0.3.0", 0, 3, 0)]
    [InlineData("V1.2.4", 1, 2, 4)]
    [InlineData("2.0.1-Preview-12", 2, 0, 1)]
    [InlineData("1.5", 1, 5, 0)]
    public void TryParseSemVer_ValidInputs(string raw, int major, int minor, int patch)
    {
        Assert.True(AppUpdateService.TryParseSemVer(raw, out Version parsed));
        Assert.Equal(new Version(major, minor, patch), parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-version")]
    [InlineData("v1")]
    public void TryParseSemVer_InvalidInputs(string? raw)
    {
        Assert.False(AppUpdateService.TryParseSemVer(raw, out _));
    }

    [Theory]
    [InlineData(AppDistributionVariant.Setup, "TagShelf-v0.3.0-win-x64-setup.exe", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData(AppDistributionVariant.Portable, "TagShelf-v0.3.0-win-x64-portable.zip", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    [InlineData(AppDistributionVariant.Lite, "TagShelf-v0.3.0-win-x64-lite.zip", "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc")]
    public void ParseLatestReleaseJson_SelectsMatchingVariantAsset(
        AppDistributionVariant variant,
        string expectedAssetName,
        string expectedSha256)
    {
        UpdateCheckResult result = AppUpdateService.ParseLatestReleaseJson(
            SampleReleaseJson("v0.3.0"),
            new Version(0, 2, 0),
            variant,
            Architecture.X64,
            etag: "\"abc\"");

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.NotNull(result.Release);
        Assert.Equal("0.3.0", result.Release!.VersionText);
        Assert.Equal(expectedAssetName, result.Release.AssetName);
        Assert.Equal(expectedSha256, result.Release.AssetSha256);
        Assert.Equal("\"abc\"", result.ETag);
    }

    [Fact]
    public void ParseLatestReleaseJson_SameOrOlderVersion_ReturnsUpToDate()
    {
        UpdateCheckResult same = AppUpdateService.ParseLatestReleaseJson(
            SampleReleaseJson("v0.2.0"),
            new Version(0, 2, 0),
            AppDistributionVariant.Setup,
            Architecture.X64);
        Assert.Equal(UpdateCheckStatus.UpToDate, same.Status);

        UpdateCheckResult older = AppUpdateService.ParseLatestReleaseJson(
            SampleReleaseJson("v0.1.9"),
            new Version(0, 2, 0),
            AppDistributionVariant.Setup,
            Architecture.X64);
        Assert.Equal(UpdateCheckStatus.UpToDate, older.Status);
    }

    [Fact]
    public void ParseLatestReleaseJson_IgnoresDraftAndPrerelease()
    {
        UpdateCheckResult draft = AppUpdateService.ParseLatestReleaseJson(
            SampleReleaseJson("v0.9.0", draft: true),
            new Version(0, 2, 0),
            AppDistributionVariant.Setup,
            Architecture.X64);
        Assert.Equal(UpdateCheckStatus.UpToDate, draft.Status);

        UpdateCheckResult prerelease = AppUpdateService.ParseLatestReleaseJson(
            SampleReleaseJson("v0.9.0", prerelease: true),
            new Version(0, 2, 0),
            AppDistributionVariant.Setup,
            Architecture.X64);
        Assert.Equal(UpdateCheckStatus.UpToDate, prerelease.Status);
    }

    [Fact]
    public void ParseLatestReleaseJson_MissingVariantAsset_ReturnsNoMatchingAsset()
    {
        UpdateCheckResult result = AppUpdateService.ParseLatestReleaseJson(
            SampleReleaseJson("v0.3.0"),
            new Version(0, 2, 0),
            AppDistributionVariant.Setup,
            Architecture.Arm64);

        Assert.Equal(UpdateCheckStatus.NoMatchingAsset, result.Status);
        Assert.NotNull(result.Release);
        Assert.Null(result.Release!.AssetDownloadUrl);
    }

    [Fact]
    public async Task CheckForUpdateAsync_Handles304NotModified_AndSendsETag()
    {
        string? capturedIfNoneMatch = null;
        var handler = new StubHttpMessageHandler(request =>
        {
            capturedIfNoneMatch = request.Headers.IfNoneMatch.FirstOrDefault()?.ToString();
            var response = new HttpResponseMessage(HttpStatusCode.NotModified);
            response.Headers.ETag = new EntityTagHeaderValue("\"etag-123\"");
            return response;
        });

        using var service = new AppUpdateService(new HttpClient(handler));
        UpdateCheckResult result = await service.CheckForUpdateAsync(
            new Version(0, 2, 0),
            AppDistributionVariant.Portable,
            Architecture.X64,
            etag: "\"etag-123\"");

        Assert.Equal("\"etag-123\"", capturedIfNoneMatch);
        Assert.True(result.NotModified);
        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
    }

    [Fact]
    public async Task FetchRemoteChangelogAsync_ReturnsMarkdownOnSuccess_AndErrorOnFailure()
    {
        var okHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("## v0.2.0: Launch of **TagShelf**\n\n- First version")
        });
        using (var service = new AppUpdateService(new HttpClient(okHandler)))
        {
            var (success, markdown, error) = await service.FetchRemoteChangelogAsync(new Version(0, 2, 0));
            Assert.True(success);
            Assert.Contains("Launch of **TagShelf**", markdown);
            Assert.Null(error);
        }

        var errHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using (var service = new AppUpdateService(new HttpClient(errHandler)))
        {
            var (success, markdown, error) = await service.FetchRemoteChangelogAsync(new Version(0, 2, 0));
            Assert.False(success);
            Assert.Null(markdown);
            Assert.Contains("404", error);
        }
    }

    [Fact]
    public async Task DownloadAndVerifyAssetAsync_VerifiesSha256_AndRejectsTamperedPayload()
    {
        byte[] payload = Encoding.UTF8.GetBytes("TagShelf release payload bytes");
        string expectedSha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload)
        });
        using var service = new AppUpdateService(new HttpClient(handler));

        var validRelease = new UpdateReleaseInfo(
            new Version(0, 3, 0),
            "0.3.0",
            "v0.3.0",
            string.Empty,
            "https://github.com/bikram-agarwal/TagShelf/releases/tag/v0.3.0",
            "TagShelf-v0.3.0-win-x64-lite.zip",
            "https://github.com/bikram-agarwal/TagShelf/releases/download/v0.3.0/TagShelf-v0.3.0-win-x64-lite.zip",
            payload.Length,
            expectedSha256);

        string destPath = Path.Combine(_tempDir, "valid.zip");
        await service.DownloadAndVerifyAssetAsync(validRelease, destPath, new Version(0, 2, 0));
        Assert.True(File.Exists(destPath));
        Assert.Equal(payload, await File.ReadAllBytesAsync(destPath));

        var badHashRelease = validRelease with { AssetSha256 = new string('0', 64) };
        string badDestPath = Path.Combine(_tempDir, "bad.zip");
        await Assert.ThrowsAsync<IOException>(() =>
            service.DownloadAndVerifyAssetAsync(badHashRelease, badDestPath, new Version(0, 2, 0)));
        Assert.False(File.Exists(badDestPath));
        Assert.False(File.Exists(badDestPath + ".part"));
    }

    [Fact]
    public void ExtractZipSafely_RejectsZipSlipTraversal()
    {
        string zipPath = Path.Combine(_tempDir, "malicious.zip");
        using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry("../escape.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("evil");
        }

        string extractDir = Path.Combine(_tempDir, "extract");
        Assert.Throws<IOException>(() => AppUpdateService.ExtractZipSafely(zipPath, extractDir));
        Assert.False(File.Exists(Path.Combine(_tempDir, "escape.txt")));
    }

    [Fact]
    public void LibraryDatabase_PersistsUpdateSettings()
    {
        string dbPath = Path.Combine(_tempDir, "library.db");
        var db = new LibraryDatabase(dbPath);

        var settings = db.LoadSettings();
        Assert.True(settings.CheckForUpdatesAutomatically);
        Assert.Null(settings.LastUpdateCheckUtc);
        Assert.Null(settings.SkippedUpdateVersion);
        Assert.Null(settings.LastUpdateCheckETag);

        settings.CheckForUpdatesAutomatically = false;
        settings.LastUpdateCheckUtc = "2026-12-15T07:00:00.0000000Z";
        settings.SkippedUpdateVersion = "0.3.0";
        settings.LastUpdateCheckETag = "\"etag-xyz\"";
        db.SaveSettings(settings);

        var reloaded = db.LoadSettings();
        Assert.False(reloaded.CheckForUpdatesAutomatically);
        Assert.Equal("2026-12-15T07:00:00.0000000Z", reloaded.LastUpdateCheckUtc);
        Assert.Equal("0.3.0", reloaded.SkippedUpdateVersion);
        Assert.Equal("\"etag-xyz\"", reloaded.LastUpdateCheckETag);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(responder(request));
        }
    }
}
