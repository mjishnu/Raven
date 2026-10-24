namespace Raven.Core.Packages;

/// <summary>
/// Picks the best package for a device from candidates of mixed architectures and versions.
/// </summary>
public static class ArchSelection
{
    /// <summary>
    /// Returns the architecture priority order based on system architecture and installer type.
    /// </summary>
    public static string[] GetArchPriorities(string archRid, bool isPackaged)
    {
        var arch = archRid?.ToLowerInvariant() ?? "x86";

        if (isPackaged)
        {
            return arch switch
            {
                "arm64" => new[] { "arm64", "x64", "x86", "neutral" },
                "x64" => new[] { "x64", "x86", "neutral" },
                "x86" => new[] { "x86", "neutral" },
                _ => new[] { arch, "neutral" },
            };
        }
        else
        {
            return arch switch
            {
                "arm64" => new[] { "arm64", "x64", "x86" },
                "x64" => new[] { "x64", "x86" },
                "x86" => new[] { "x86" },
                _ => new[] { arch },
            };
        }
    }

    /// <summary>
    /// Parses filename or architecture string to a standardized architecture name.
    /// </summary>
    public static string ParseArchString(string? name, bool isPackaged)
    {
        if (string.IsNullOrWhiteSpace(name))
            return isPackaged ? "neutral" : "x86";

        var lower = name.ToLowerInvariant();

        // A package full name is identity_version_architecture_resource_publisher.
        // Identity and publisher text can themselves contain architecture-like words.
        if (isPackaged)
        {
            var components = Path.GetFileName(lower).Split('_');
            if (components.Length >= 5 && Version.TryParse(components[1], out _))
                return components[2] switch
                {
                    "amd64" => "x64",
                    "aarch64" => "arm64",
                    "x32" => "x86",
                    var architecture => architecture,
                };
        }

        // arm64 must be checked before the bare "arm" token below, since "arm64" contains "arm".
        if (lower.Contains("arm64") || lower.Contains("aarch64"))
            return "arm64";
        if (lower.Contains("x64") || lower.Contains("amd64"))
            return "x64";
        if (lower.Contains("x86") || lower.Contains("x32"))
            return "x86";
        if (ContainsArchToken(lower, "arm"))
            return "arm";
        if (isPackaged && lower.Contains("neutral"))
            return "neutral";

        return isPackaged ? "neutral" : "x86";
    }

    /// <summary>
    /// Returns true if <paramref name="token"/> appears in <paramref name="value"/> bounded by
    /// non-alphanumeric characters (or string boundaries), so it represents a standalone
    /// architecture token rather than an incidental substring of a longer word.
    /// </summary>
    private static bool ContainsArchToken(string value, string token)
    {
        var idx = 0;
        while ((idx = value.IndexOf(token, idx, StringComparison.Ordinal)) >= 0)
        {
            var leftOk = idx == 0 || !char.IsLetterOrDigit(value[idx - 1]);
            var end = idx + token.Length;
            var rightOk = end == value.Length || !char.IsLetterOrDigit(value[end]);

            if (leftOk && rightOk)
                return true;

            idx = end;
        }

        return false;
    }

    /// <summary>
    /// Orders candidate packages by architecture preference and version.
    /// Native architecture is preferred over fallbacks (e.g. x64 over x86 regardless of version),
    /// but a Neutral package will be prioritized if its version is strictly newer than the native build.
    /// </summary>
    public static IEnumerable<T> OrderCandidatesByVersionAndArch<T, TVersion>(
        IEnumerable<T> candidates,
        Func<T, string?> getArchName,
        Func<T, TVersion> getVersion,
        string archRid,
        bool isPackaged
    )
    {
        var priorities = GetArchPriorities(archRid, isPackaged);

        var compatible = candidates
            .Select(c =>
            {
                var arch = ParseArchString(getArchName(c), isPackaged);
                var rank = Array.IndexOf(priorities, arch);
                return (Candidate: c, Arch: arch, Rank: rank, Version: getVersion(c));
            })
            .Where(x => x.Rank >= 0)
            .ToList();

        if (compatible.Count == 0)
            return Array.Empty<T>();

        var neutralRank = Array.IndexOf(priorities, "neutral");
        var comparer = Comparer<TVersion>.Default;

        var bestNeutral = compatible
            .Where(x => x.Rank == neutralRank)
            .OrderByDescending(x => x.Version, comparer)
            .FirstOrDefault();

        var bestArch = priorities
            .Where(p => p != "neutral")
            .Select(p => compatible
                .Where(x => x.Arch == p)
                .OrderByDescending(x => x.Version, comparer)
                .FirstOrDefault())
            .FirstOrDefault(x => x.Candidate != null);

        bool preferNeutral = bestNeutral.Candidate != null &&
            (bestArch.Candidate == null || comparer.Compare(bestNeutral.Version, bestArch.Version) > 0);

        return compatible
            .OrderByDescending(x => preferNeutral ? (x.Rank == neutralRank ? 1 : 0) : (x.Rank == neutralRank ? -1 : 0))
            .ThenBy(x => x.Rank)
            .ThenByDescending(x => x.Version, comparer)
            .Select(x => x.Candidate);
    }
}
