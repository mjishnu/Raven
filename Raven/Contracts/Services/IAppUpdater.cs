using Raven.Services;

namespace Raven.Contracts.Services;

public interface IAppUpdater
{
    Task<GitHubReleaseInfo> GetLatestAsync(CancellationToken cancellationToken);
    Task StartUpdateAsync(GitHubReleaseInfo release, IProgress<double>? progress, CancellationToken cancellationToken);
}
