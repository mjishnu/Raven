using Raven.Core.Updates;

namespace Raven.Contracts.Services;

public interface IAppUpdater
{
    bool IsWinGetManaged => false;
    Task<GitHubReleaseInfo> GetLatestAsync(CancellationToken cancellationToken);
    Task StartUpdateAsync(GitHubReleaseInfo release, IProgress<double>? progress, CancellationToken cancellationToken);
}
