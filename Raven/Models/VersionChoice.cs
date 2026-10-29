using Raven.Contracts.Services;
using Raven.Core.Downloads;

namespace Raven.Models;

public enum VersionKind { Native, Compatible, Universal }

/// <summary>A version's automatically chosen build with architecture information and its Latest label.</summary>
public sealed partial record VersionChoice(PackageVersionTarget Target, bool IsLatest, VersionKind Kind, string ArchText)
{
    public static IReadOnlyList<VersionChoice> From(
        IReadOnlyList<PackageVersionTarget> targets, string deviceArchRid, ILocalizer localizer) =>
        targets.Select((target, index) =>
        {
            var kind = target.Architecture == "neutral" ? VersionKind.Universal
                : string.Equals(target.Architecture, deviceArchRid, StringComparison.OrdinalIgnoreCase)
                    ? VersionKind.Native : VersionKind.Compatible;
            return new VersionChoice(target, index == 0, kind,
                $"{target.Architecture} · {localizer.Get("AppPage_Version_" + kind)}");
        }).ToList();
}
