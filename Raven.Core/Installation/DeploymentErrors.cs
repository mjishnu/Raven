using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace Raven.Core.Installation;

/// <summary>
/// Classifies package deployment failures by HRESULT. Pure logic — the localized messages and
/// dialogs built on top of it live in the app's <c>InstallHelper</c>.
/// </summary>
public static partial class DeploymentErrors
{
    public const int ERROR_PACKAGED_SERVICE_REQUIRES_ADMIN = unchecked((int)0x80073D28);
    public const int ERROR_INSTALL_CONFLICTING_PACKAGE = unchecked((int)0x80073D06);

    /// <summary>
    /// Extracts the underlying deployment <see cref="COMException"/> from an exception.
    /// The deployment engine may throw a raw COMException or
    /// <see cref="AppPackageInstaller"/> may wrap it in an <see cref="InvalidOperationException"/>.
    /// </summary>
    public static COMException? TryGetDeploymentCOMException(Exception? exception) =>
        exception switch
        {
            COMException direct => direct,
            InvalidOperationException { InnerException: COMException inner } => inner,
            _ => null,
        };

    public static bool IsPackagedServiceAdminRequired(int hresult) =>
        hresult == ERROR_PACKAGED_SERVICE_REQUIRES_ADMIN;

    public static bool IsNewerOrSameVersionInstalled(int hresult) =>
        hresult == ERROR_INSTALL_CONFLICTING_PACKAGE;

    public static bool IsAdminRequired(Exception? exception)
    {
        var comEx = TryGetDeploymentCOMException(exception);
        return comEx != null && IsPackagedServiceAdminRequired(comEx.HResult);
    }

    public static bool IsForceInstallable(Exception? exception)
    {
        var comEx = TryGetDeploymentCOMException(exception);
        return comEx != null && IsNewerOrSameVersionInstalled(comEx.HResult);
    }

    public static bool IsDependencyProvidedButNotUsedError(Exception? exception)
    {
        var comEx = TryGetDeploymentCOMException(exception);
        if (comEx != null && comEx.HResult == unchecked((int)0x80073CF3))
        {
            var message = exception?.Message ?? "";
            return message.Contains("was provided but not used", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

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
    /// Returns the display names of the packages a deployment error says are in use.
    /// </summary>
    public static List<string> ParseBlockingProcesses(Exception exception)
    {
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
