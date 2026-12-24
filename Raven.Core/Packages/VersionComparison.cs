namespace Raven.Core.Packages;

public static class VersionComparison
{
    public static bool IsStoreNewer(string? storeVersion, string? installedVersion) =>
        System.Version.TryParse(installedVersion, out var installedV) && IsStoreNewer(storeVersion, installedV);

    public static bool IsStoreNewer(string? storeVersion, Version? installedV)
    {
        if (string.IsNullOrWhiteSpace(storeVersion) || installedV is null)
            return false;

        if (System.Version.TryParse(storeVersion, out var storeV))
        {
            // Skip when the major components differ by more than 100× — this indicates
            // the two versions use incompatible schemes (e.g. semantic 0.1.0.1 vs
            // calendar-based 2018.2.3.3) and cannot be meaningfully compared.
            var installedMajor = Math.Max(1, installedV.Major);
            var storeMajor = Math.Max(1, storeV.Major);
            var ratio = (double)Math.Max(storeMajor, installedMajor)
                              / Math.Min(storeMajor, installedMajor);
            if (ratio > 100)
                return false;

            return storeV > installedV;
        }

        return false;
    }
}
