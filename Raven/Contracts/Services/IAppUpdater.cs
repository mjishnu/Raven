using Raven.Core.Updates;

namespace Raven.Contracts.Services;

public interface IAppUpdater
{
    bool IsWinGetManaged => false;
    bool IsUnsupportedLocation => false;
    Task<GitHubReleaseInfo> GetLatestAsync(CancellationToken cancellationToken);
    Task StartUpdateAsync(GitHubReleaseInfo release, IProgress<double>? progress, CancellationToken cancellationToken);
}
