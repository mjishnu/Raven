using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace Raven.Core.Installation;

/// <summary>
/// Classifies package deployment failures by HRESULT. Pure logic — the localized messages and
/// dialogs built on top of it live in the app's <c>InstallErrorMessages</c> and <c>DialogService</c>.
/// </summary>
public static partial class DeploymentErrors
{
    public const int ErrorPackagedServiceRequiresAdmin = unchecked((int)0x80073D28);
    public const int ErrorInstallConflictingPackage = unchecked((int)0x80073D06);
    public const int ErrorPackagesInUse = unchecked((int)0x80073D02);
    public const int ErrorInvalidPackage = unchecked((int)0x80073CF3);

    /// <summary>
    /// The deployment HRESULT of a failure: a <see cref="PackageDeploymentException"/>'s own
    /// <see cref="PackageDeploymentException.OuterHResult"/> (it may carry no inner exception), or a
    /// direct or wrapped <see cref="COMException"/>'s. Null for any other exception, whatever its HResult.
    /// </summary>
    public static int? TryGetDeploymentHResult(Exception? exception) =>
        exception switch
        {
            PackageDeploymentException typed => typed.OuterHResult,
            COMException direct => direct.HResult,
            InvalidOperationException { InnerException: COMException inner } => inner.HResult,
            _ => null,
        };

    public static bool IsPackagesInUse(Exception? exception) =>
        TryGetDeploymentHResult(exception) == ErrorPackagesInUse
        || exception is PackageDeploymentException { ExtendedHResult: ErrorPackagesInUse };

    public static bool IsPackagedServiceAdminRequired(int hresult) =>
        hresult == ErrorPackagedServiceRequiresAdmin;

    public static bool IsNewerOrSameVersionInstalled(int hresult) =>
        hresult == ErrorInstallConflictingPackage;

    public static bool IsAdminRequired(Exception? exception) =>
        TryGetDeploymentHResult(exception) is int hresult && IsPackagedServiceAdminRequired(hresult);

    public static bool IsForceInstallable(Exception? exception) =>
        TryGetDeploymentHResult(exception) is int hresult && IsNewerOrSameVersionInstalled(hresult);

    public static bool IsDependencyProvidedButNotUsedError(Exception? exception) =>
        TryGetDeploymentHResult(exception) == ErrorInvalidPackage
        && exception!.Message.Contains("was provided but not used", StringComparison.OrdinalIgnoreCase);

    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns the display names of the packages an in-use error lists; empty for any other failure.
    /// </summary>
    public static List<string> ParseBlockingProcesses(Exception exception)
    {
        if (!IsPackagesInUse(exception))
            return [];

        var message = exception.Message;
        if (string.IsNullOrWhiteSpace(message))
            return [];

        var results = new List<string>();

        // Extract package full names from the error message. Windows lists blocking
        // packages by their full name (Name_Version_Arch__PublisherId) in 0x80073D02
        // errors.
        var pkgMatches = PackageFullNameRegex().Matches(message);

        foreach (Match m in pkgMatches)
        {
            var fullName = m.Groups[1].Value;
            var nameEnd = fullName.IndexOf('_');
            var displayName = nameEnd > 0 ? fullName[..nameEnd] : fullName;
            results.Add(displayName);
        }

        return results.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    [GeneratedRegex(@"([A-Za-z0-9\.\-]+_[\d\.]+_[a-z0-9]+__[a-z0-9]{13})", RegexOptions.IgnoreCase)]
    private static partial Regex PackageFullNameRegex();
}
