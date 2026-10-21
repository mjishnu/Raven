using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Raven.Core.Updates;

public sealed partial class GitHubUpdaterService(HttpClient client, SelfUpdateOptions options, ILogger<GitHubUpdaterService> logger, SelfUpdateFiles files)
{
    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");
    public async Task<GitHubReleaseInfo> GetLatestReleaseAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/mjishnu/raven/releases/latest");
        request.Headers.UserAgent.ParseAdd("Raven-Updater");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var streamLifetime = stream.ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? string.Empty;
        var latest = TryParseVersion(tag);
        if (latest is null || options.CurrentVersion is null)
            LogUnknownVersion(logger, tag);
        var asset = SelectZipAsset(root.GetProperty("assets"), options.Architecture, options.IsSelfContained);
        if (asset is null && (latest is null || options.CurrentVersion is null || latest <= options.CurrentVersion))
            return new GitHubReleaseInfo(tag, latest, options.CurrentVersion, string.Empty, string.Empty);
        if (asset is null) throw new InvalidOperationException("No matching release zip asset was found.");
        return new GitHubReleaseInfo(tag, latest, options.CurrentVersion, asset.Name, asset.DownloadUrl,
            root.TryGetProperty("prerelease", out var prerelease) ? prerelease.GetBoolean() : IsPreRelease(tag),
            IsPreRelease(options.InformationalVersion), asset.Digest);
    }

    public async Task<PreparedSelfUpdate> PrepareUpdateAsync(GitHubReleaseInfo release, IProgress<double>? progress,
        CancellationToken cancellationToken = default)
    {
        if (IsWinGetManaged(options.ApplicationDirectory))
            throw new InvalidOperationException("This installation is managed by WinGet.");
        var expected = ParseDigest(release.Digest); // Fail closed before creating or downloading anything.
        var workspace = Path.Combine(options.WorkspaceRoot, Guid.NewGuid().ToString("N"));
        FileStream? lease = null;
        var handedOff = false;
        try
        {
            Directory.CreateDirectory(workspace);
            File.WriteAllText(Path.Combine(workspace, SelfUpdateFiles.WorkspaceMarker), "Raven self-update staging v1");
            lease = new FileStream(Path.Combine(workspace, "lease"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            var zip = Path.Combine(workspace, "release.zip");
            using (var response = await client.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var inputLifetime = input.ConfigureAwait(false);
                var output = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await using var outputLifetime = output.ConfigureAwait(false);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long total = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    hash.AppendData(buffer, 0, count);
                    total += count;
                    if (response.Content.Headers.ContentLength is > 0 and var length)
                        progress?.Report(Math.Clamp((double)total / length, 0, 1));
                }
                if (!CryptographicOperations.FixedTimeEquals(expected, hash.GetHashAndReset()))
                    throw new InvalidDataException("The downloaded release does not match GitHub's SHA-256 digest.");
            }

            var extract = Path.Combine(workspace, "extract");
            // Task.Run also keeps zip directory parsing and synchronous setup off the UI thread.
            await Task.Run(() => ZipFile.ExtractToDirectoryAsync(zip, extract, cancellationToken), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var source = files.ResolveSourceDirectory(extract);
            if (!File.Exists(files.ResolveFile(source, "Raven.exe"))
                || !File.Exists(files.ResolveFile(source, "Raven.Updater.exe")))
                throw new InvalidDataException("The release is missing Raven or its updater.");

            var runner = Path.Combine(workspace, "runner");
            Directory.CreateDirectory(runner);
            foreach (var file in Directory.EnumerateFiles(options.ApplicationDirectory, "Raven.Updater*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = Path.Combine(runner, Path.GetFileName(file));
                File.Copy(file, destination);
                try { File.Delete(destination + ":Zone.Identifier"); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (!File.Exists(Path.Combine(runner, "Raven.Updater.exe")))
                throw new FileNotFoundException("The installed updater is missing.");
            progress?.Report(1);
            handedOff = true;
            return new PreparedSelfUpdate(workspace, source, lease, files);
        }
        finally
        {
            if (!handedOff)
            {
                if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
                files.TryDeleteWorkspace(workspace);
            }
        }
    }

    public static byte[] ParseDigest(string? digest)
    {
        if (digest is null || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            || digest.Length != 71 || digest.AsSpan(7).ContainsAnyExcept(HexDigits))
            throw new InvalidDataException("The release asset has no valid SHA-256 digest. Update was not started.");
        return Convert.FromHexString(digest[7..]);
    }

    public static bool IsWinGetManaged(string directory) =>
        ("\\" + directory.Replace('/', '\\').Trim('\\') + "\\").Contains("\\WinGet\\Packages\\", StringComparison.OrdinalIgnoreCase);

    public static Version? TryParseVersion(string tag)
    {
        var version = StripPrefix(tag).Split('-', '+')[0];
        return Version.TryParse(version, out var parsed) ? parsed : null;
    }

    private static string StripPrefix(string tag)
    {
        var trimmed = tag.Trim();
        return trimmed.StartsWith('v') || trimmed.StartsWith('V') ? trimmed[1..] : trimmed;
    }
    private static bool IsPreRelease(string tag) => StripPrefix(tag).Split('+')[0].Contains('-');

    public static ReleaseAsset? SelectZipAsset(JsonElement assets, Architecture architecture, bool selfContained)
    {
        var token = architecture switch { Architecture.X64 => "x64", Architecture.X86 => "x86", Architecture.Arm64 => "arm64", _ => string.Empty };
        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString();
            var url = asset.GetProperty("browser_download_url").GetString();
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)
                || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = Path.GetFileNameWithoutExtension(name).Split('-', '_', '.');
            if (string.IsNullOrEmpty(token) || !parts.Contains(token, StringComparer.OrdinalIgnoreCase)
                || name.Contains("self-contained", StringComparison.OrdinalIgnoreCase) != selfContained) continue;
            return new ReleaseAsset(name, url, asset.TryGetProperty("digest", out var digest) && digest.ValueKind == JsonValueKind.String ? digest.GetString() : null);
        }
        return null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cannot parse the running or release version ({Tag}); treating Raven as up to date")]
    private static partial void LogUnknownVersion(ILogger logger, string tag);
}

public sealed record ReleaseAsset(string Name, string DownloadUrl, string? Digest);
