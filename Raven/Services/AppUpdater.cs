using System.Diagnostics;
using System.Globalization;
using Raven.Contracts.Services;

namespace Raven.Services;

/// <summary>The app owns launch and exit; Core owns release discovery and verified staging.</summary>
public sealed class AppUpdater(Raven.Core.Updates.GitHubUpdaterService updates, SelfUpdateOptions options,
    IProxyService proxy) : IAppUpdater
{
    public bool IsWinGetManaged => Raven.Core.Updates.GitHubUpdaterService.IsWinGetManaged(options.ApplicationDirectory);
    public bool IsUnsupportedLocation
    {
        get
        {
            try
            {
                return !string.Equals(new SelfUpdateFiles().ResolveFile(options.ApplicationDirectory, "Raven.exe"),
                    Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return true;
            }
        }
    }

    public Task<GitHubReleaseInfo> GetLatestAsync(CancellationToken cancellationToken) => updates.GetLatestReleaseAsync(cancellationToken);

    public async Task StartUpdateAsync(GitHubReleaseInfo release, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (IsWinGetManaged) throw new InvalidOperationException("Use winget upgrade to update this installation.");
        if (IsUnsupportedLocation) throw new InvalidOperationException("This install location requires a manual update.");
        if (release.IsUpToDate) throw new InvalidOperationException("No verified newer release is available.");
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate Raven's executable.");
        using var prepared = await updates.PrepareUpdateAsync(release, progress, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        using var handoff = new SelfUpdateProxyHandoff(CaptureProxy(proxy.Current));
        var start = new ProcessStartInfo(prepared.UpdaterPath) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(prepared.UpdaterPath) };
        foreach (var argument in new[] { "--pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
            "--source", prepared.SourceDirectory, "--target", options.ApplicationDirectory, "--exe", executable,
            "--workspace", prepared.WorkspaceDirectory, "--failure-marker", options.FailureMarkerPath,
            "--digest", release.Digest!, "--proxy-pipe", handoff.PipeName })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The updater did not start.");
        // Transfer before returning: the helper receives this before waiting for Raven to exit.
        await handoff.SendAsync(process.Id, cancellationToken);
        prepared.HandOff();
    }

    internal static SelfUpdateProxy CaptureProxy(ProxyConfig config) => config.Mode switch
    {
        ProxyMode.None => new(false),
        ProxyMode.Custom => new(true, config.Url, config.Username, config.Password),
        _ => new(),
    };
}
