namespace Raven.Core.Installation;

/// <summary>How to deploy a package. <c>default</c> is a normal interactive install.</summary>
/// <param name="InstallDependenciesSeparately">Register the dependencies one by one before the main package.</param>
/// <param name="Policy">What to do when the app is running.</param>
/// <param name="ForceUpdateFromAnyVersion">Allow installing over the same or a newer version (a "force install").</param>
public readonly record struct PackageInstallOptions(
    bool InstallDependenciesSeparately = false,
    InstallPolicy Policy = InstallPolicy.ForceShutdown,
    bool ForceUpdateFromAnyVersion = false
);
