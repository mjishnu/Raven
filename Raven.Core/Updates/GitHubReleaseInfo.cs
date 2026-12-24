namespace Raven.Core.Updates;

public sealed record GitHubReleaseInfo(
    string TagName,
    Version? LatestVersion,
    Version? CurrentVersion,
    string AssetName,
    string DownloadUrl,
    bool IsPreRelease = false,
    bool IsCurrentPreRelease = false,
    string? Digest = null
)
{
    /// <summary>
    /// Whether the user is already on the latest stable version.
    /// </summary>
    public bool IsUpToDate
    {
        get
        {
            // Never offer a pre-release as an update to anyone.
            if (IsPreRelease)
                return true;

            if (LatestVersion is null || CurrentVersion is null)
                return true;

            // Current build is a pre-release (e.g. 1.0.0.1-beta) with the same
            // numeric version as the latest stable → should upgrade.
            if (IsCurrentPreRelease && LatestVersion == CurrentVersion)
                return false;

            return LatestVersion <= CurrentVersion;
        }
    }
}
