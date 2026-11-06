using System.IO.Compression;
using System.Net;
using ProcessorArchitecture = System.Runtime.InteropServices.Architecture;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Raven.Tests.Updates;

public sealed class GitHubUpdaterServiceTests
{
    [Fact]
    public async Task PreparedRunner_CannotBeChangedBeforeProcessHandoff()
    {
        using var fixture = new SelfUpdateFixture();
        var bytes = Payload();
        using var client = Client(bytes);
        var service = new GitHubUpdaterService(client, Options(fixture), NullLogger<GitHubUpdaterService>.Instance, new SelfUpdateFiles());
        using var prepared = await service.PrepareUpdateAsync(Release(bytes), null, TestContext.Current.CancellationToken);

        Assert.Throws<IOException>(() => File.WriteAllText(prepared.UpdaterPath, "replaced runner"));
    }

    [Theory]
    [InlineData("v0.9", false)]
    [InlineData("v1.0", false)]
    [InlineData("broken", false)]
    [InlineData("v2.0", true)]
    public async Task MissingAsset_IsAnErrorOnlyForANewerRelease(string tag, bool newer)
    {
        using var fixture = new SelfUpdateFixture();
        using var client = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"tag_name":"{{tag}}","assets":[]}"""),
        }));
        var service = new GitHubUpdaterService(client, Options(fixture), NullLogger<GitHubUpdaterService>.Instance, new SelfUpdateFiles());
        if (newer)
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetLatestReleaseAsync(TestContext.Current.CancellationToken));
        else
            Assert.True((await service.GetLatestReleaseAsync(TestContext.Current.CancellationToken)).IsUpToDate);
    }

    [Theory]
    [InlineData(" V2.3.4-beta+build ", "2.3.4")]
    [InlineData("v1.2.3.4", "1.2.3.4")]
    [InlineData("bad", null)]
    [InlineData("", null)]
    public void VersionParsing(string tag, string? expected) => Assert.Equal(expected, GitHubUpdaterService.TryParseVersion(tag)?.ToString());

    [Fact]
    public void AssetSelection_RequiresTheRunningArchitectureAndDeploymentVariant()
    {
        using var json = JsonDocument.Parse("""
            [{"name":"raven-arm64.zip","browser_download_url":"https://example.invalid/arm"},
             {"name":"raven-x64-self-contained.zip","browser_download_url":"https://example.invalid/sc","digest":"sha256:abc"},
             {"name":"raven-x64.zip","browser_download_url":"https://example.invalid/fd","digest":null}]
            """);
        Assert.EndsWith("/sc", GitHubUpdaterService.SelectZipAsset(json.RootElement, ProcessorArchitecture.X64, true)!.DownloadUrl);
        Assert.Null(GitHubUpdaterService.SelectZipAsset(json.RootElement, ProcessorArchitecture.X86, false));
        Assert.EndsWith("/fd", GitHubUpdaterService.SelectZipAsset(json.RootElement, ProcessorArchitecture.X64, false)!.DownloadUrl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sha1:abcd")]
    [InlineData("sha256:abcd")]
    public void MissingOrMalformedDigests_FailClosed(string? digest) =>
        Assert.Throws<InvalidDataException>(() => GitHubUpdaterService.ParseDigest(digest));

    [Theory]
    [InlineData(@"C:\Users\a\AppData\Local\Microsoft\WinGet\Packages\Raven_x\Raven", true)]
    [InlineData(@"C:\MICROSOFT\WINGET\PACKAGES\Raven", true)]
    [InlineData(@"C:\Microsoft\WinGet\PackagesOther\Raven", false)]
    [InlineData(@"C:\Program Files\WinGet\Packages\Raven_x\Raven", true)]
    [InlineData(@"C:\Program Files\WinGet\PackagesOther\Raven", false)]
    [InlineData(@"C:\Raven", false)]
    public void WinGetOwnershipDetection(string path, bool expected) => Assert.Equal(expected, GitHubUpdaterService.IsWinGetManaged(path));

    [Fact]
    public void SourceResolution_PreservesRootFiles_AndUnwrapsOneDirectory()
    {
        using var fixture = new SelfUpdateFixture();
        var extract = fixture.DirectoryPath("extract");
        var nested = Path.Combine(extract, "payload");
        Directory.CreateDirectory(nested);
        Assert.Equal(nested, new SelfUpdateFiles().ResolveSourceDirectory(extract));
        File.WriteAllText(Path.Combine(extract, "Raven.exe"), "root");
        Assert.Equal(extract, new SelfUpdateFiles().ResolveSourceDirectory(extract));
    }

    [Fact]
    public async Task ValidDigest_StagesPayloadAndInstalledRunner_ThenDisposalCleansEverything()
    {
        using var fixture = new SelfUpdateFixture();
        var bytes = Payload();
        using var client = Client(bytes);
        var options = Options(fixture);
        var service = new GitHubUpdaterService(client, options, NullLogger<GitHubUpdaterService>.Instance, new SelfUpdateFiles());
        using (var prepared = await service.PrepareUpdateAsync(Release(bytes), null, TestContext.Current.CancellationToken))
        {
            Assert.Equal("new", File.ReadAllText(Path.Combine(prepared.SourceDirectory, "Raven.exe")));
            Assert.Equal("installed updater", File.ReadAllText(prepared.UpdaterPath));
        }
        Assert.Empty(Directory.GetDirectories(options.WorkspaceRoot));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DigestMismatchOrBrokenZip_NeverLeavesStaging(bool brokenZip)
    {
        using var fixture = new SelfUpdateFixture();
        var bytes = brokenZip ? Encoding.UTF8.GetBytes("not a zip") : Payload();
        using var client = Client(bytes);
        var options = Options(fixture);
        var service = new GitHubUpdaterService(client, options, NullLogger<GitHubUpdaterService>.Instance, new SelfUpdateFiles());
        var release = Release(bytes) with { Digest = brokenZip ? Release(bytes).Digest : "sha256:" + new string('0', 64) };
        await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareUpdateAsync(release, null, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetDirectories(options.WorkspaceRoot));
    }

    [Fact]
    public async Task HttpFailure_CleansItsOwnedWorkspace()
    {
        using var fixture = new SelfUpdateFixture();
        using var client = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var options = Options(fixture);
        var service = new GitHubUpdaterService(client, options, NullLogger<GitHubUpdaterService>.Instance, new SelfUpdateFiles());
        await Assert.ThrowsAsync<HttpRequestException>(() => service.PrepareUpdateAsync(Release(Payload()), null, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetDirectories(options.WorkspaceRoot));
    }

    [Fact]
    public async Task MissingDigest_DoesNotDownloadOrStage()
    {
        using var fixture = new SelfUpdateFixture();
        using var client = new HttpClient(new Handler(_ => throw new InvalidOperationException("No network request is allowed")));
        var options = Options(fixture);
        var service = new GitHubUpdaterService(client, options, NullLogger<GitHubUpdaterService>.Instance, new SelfUpdateFiles());
        await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareUpdateAsync(Release(Payload()) with { Digest = null }, null, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetDirectories(options.WorkspaceRoot));
    }

    [Fact]
    public async Task CancellationDuringDownload_RemovesPartialBytes()
    {
        using var fixture = new SelfUpdateFixture();
        using var cancel = new CancellationTokenSource();
        using var client = new HttpClient(new Handler(_ =>
        {
            cancel.Cancel();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload()) };
        }));
        var options = Options(fixture);
        var service = new GitHubUpdaterService(client, options, NullLogger<GitHubUpdaterService>.Instance, new SelfUpdateFiles());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.PrepareUpdateAsync(Release(Payload()), null, cancel.Token));
        Assert.Empty(Directory.GetDirectories(options.WorkspaceRoot));
    }

    [Fact]
    public async Task CancellationAfterVerifiedDownload_BeforeExtraction_CleansStaging()
    {
        using var fixture = new SelfUpdateFixture();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var bytes = Payload();
        using var client = Client(bytes);
        var options = Options(fixture);
        var service = new GitHubUpdaterService(client, options, NullLogger<GitHubUpdaterService>.Instance, new SelfUpdateFiles());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.PrepareUpdateAsync(Release(bytes), new InlineProgress(_ => cancel.Cancel()), cancel.Token));
        Assert.Empty(Directory.GetDirectories(options.WorkspaceRoot));
    }

    [Fact]
    public async Task GitHubResponse_RetainsAssetDigest_AndUnknownVersionIsUpToDate()
    {
        using var fixture = new SelfUpdateFixture();
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.Contains("Raven-Updater", request.Headers.UserAgent.ToString(), StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""
                {"tag_name":"broken","prerelease":false,"assets":[{"name":"raven-x64.zip","browser_download_url":"https://example.invalid/release","digest":"sha256:abc"}]}
                """) };
        }));
        var release = await new GitHubUpdaterService(client, Options(fixture), NullLogger<GitHubUpdaterService>.Instance, new SelfUpdateFiles()).GetLatestReleaseAsync(TestContext.Current.CancellationToken);
        Assert.Equal("sha256:abc", release.Digest);
        Assert.True(release.IsUpToDate);
    }

    private static SelfUpdateOptions Options(SelfUpdateFixture fixture)
    {
        var app = fixture.DirectoryPath("installed");
        File.WriteAllText(Path.Combine(app, "Raven.Updater.exe"), "installed updater");
        return new SelfUpdateOptions { ApplicationDirectory = app, WorkspaceRoot = fixture.DirectoryPath("staging"), CurrentVersion = new Version(1, 0), Architecture = ProcessorArchitecture.X64, IsSelfContained = false };
    }
    private static GitHubReleaseInfo Release(byte[] bytes) => new("v2.0", new Version(2, 0), new Version(1, 0), "raven-x64.zip", "https://example.invalid/release", Digest: "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)));
    private static byte[] Payload()
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var name in new[] { "Raven.exe", "Raven.Updater.exe" })
                using (var writer = new StreamWriter(zip.CreateEntry("payload/" + name).Open())) writer.Write("new");
        return memory.ToArray();
    }
    private static HttpClient Client(byte[] bytes) => new(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }));
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(response(request));
    }
    private sealed class InlineProgress(Action<double> report) : IProgress<double> { public void Report(double value) => report(value); }
}
