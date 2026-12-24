using System.Xml.Linq;
using Raven.Core.Packages;
using Windows.Management.Deployment;

namespace Raven.Core.Installation;

/// <summary>
/// Makes a loose app usable: installs its dependency packages and registers its loose manifest in
/// development mode, or (for an unregistered install) just finds the executable to run.
/// </summary>
public sealed class LooseAppRegistrar(PackageDeployer deployer)
{
    private readonly Func<string, Action<int>, CancellationToken, Task> _register = RegisterAsync;

    internal LooseAppRegistrar(PackageDeployer deployer, Func<string, Action<int>, CancellationToken, Task> register)
        : this(deployer) => _register = register;

    internal Task RegisterAppAsync(string folder, Action<int> progress, CancellationToken token) =>
        _register(folder, progress, token);

    /// <summary>Installs the dependency packages that exist and aren't installed yet; failures are skipped.</summary>
    public async Task InstallDependenciesAsync(IEnumerable<string>? dependencyPaths, CancellationToken cancellationToken)
    {
        var uris = (dependencyPaths ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(File.Exists)
            .Select(p => new Uri(Path.GetFullPath(p)))
            .ToList();

        if (uris.Count == 0)
            return;

        await deployer.InstallDependenciesAsync(
            new PackageManager(),
            uris,
            forceAppShutdown: true,
            forceUpdateFromAnyVersion: false,
            deferRegistration: false,
            skipInstalled: true,
            onInstalled: null,
            cancellationToken
        ).ConfigureAwait(false);
    }

    /// <summary>Registers the loose manifest in development mode. <paramref name="onPercent"/> runs from 0 to 100.</summary>
    /// <exception cref="PackageDeploymentException">Windows refused the registration.</exception>
    public static async Task RegisterAsync(string appFolder, Action<int> onPercent, CancellationToken cancellationToken)
    {
        // null, not []: an empty collection expression lowers to Array.Empty<Uri>(), and under
        // NativeAOT CsWinRT has no generated IIterable<Uri> CCW for Uri[], so marshaling it throws
        // InvalidCastException. Dependencies were already added; null means "none".
        var operation = new PackageManager().RegisterPackageAsync(
            new Uri(Path.Combine(appFolder, "AppxManifest.xml")),
            null,
            DeploymentOptions.DevelopmentMode | DeploymentOptions.ForceApplicationShutdown);

        await PackageDeployer.RunAsync(operation, onPercent, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The executable the manifest names, when it exists in the folder.</summary>
    public static string? FindExecutable(string appFolder, string manifestXml)
    {
        var app = XDocument.Parse(manifestXml).Descendants().FirstOrDefault(e => e.Name.LocalName == "Application");
        var exeName = (string?)app?.Attribute("Executable");
        if (string.IsNullOrEmpty(exeName))
            return null;

        var exePath = LoosePackageInspector.ResolveFileReference(appFolder, exeName);
        return exePath is not null && File.Exists(exePath) ? exePath : null;
    }
}
