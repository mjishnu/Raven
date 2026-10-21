using System.Runtime.InteropServices;
using Raven.Contracts.Services;

namespace Raven.Helpers;

/// <summary>Localized, user-facing text for package-job failures.</summary>
public static class InstallErrorMessages
{
    public static string GetFriendlyErrorMessage(Exception exception, ILocalizer localizer) =>
        exception switch
        {
            PackageDeploymentException pde => GetFriendlyMsixError(pde.OuterHResult, pde.Message, localizer, pde.ExtendedHResult),
            UnauthorizedAccessException ua => localizer.Format("Install_Error_AccessDenied", ua.Message),
            _ when DeploymentErrors.TryGetDeploymentCOMException(exception) is COMException com =>
                GetFriendlyMsixError(com.HResult, exception.Message, localizer),
            _ => exception.Message,
        };

    private static string GetFriendlyMsixError(int hresult, string message, ILocalizer localizer, int? extendedHresult = null)
    {
        const int ERROR_DEPLOYMENT_IN_PROGRESS = unchecked((int)0x80073D01);
        const int ERROR_INVALID_PACKAGE = unchecked((int)0x80073CF3);
        const int ERROR_PACKAGE_NOT_FOUND = unchecked((int)0x80073CFA);
        const int ERROR_DEPLOYMENT_FAILURE = unchecked((int)0x80073CF9);
        const int ERROR_PACKAGE_RESTRICTED = unchecked((int)0x80073CFF);

        return hresult switch
        {
            DeploymentErrors.ErrorInstallConflictingPackage => localizer.Get("Install_Error_ConflictingVersion"),
            ERROR_DEPLOYMENT_IN_PROGRESS => localizer.Get("Install_Error_DeploymentInProgress"),
            ERROR_INVALID_PACKAGE => localizer.Get("Install_Error_InvalidPackage"),
            ERROR_PACKAGE_NOT_FOUND => localizer.Get("Install_Error_PackageNotFound"),
            ERROR_PACKAGE_RESTRICTED => localizer.Get("Install_Error_SignatureVerificationHint"),
            ERROR_DEPLOYMENT_FAILURE => localizer.Format("Install_Error_DeploymentFailure",
                extendedHresult is { } extended ? GetFriendlyExtendedError(extended, localizer) ?? "" : ""
            ).Trim(),
            DeploymentErrors.ErrorPackagedServiceRequiresAdmin => localizer.Get("Install_Error_AdminRequired"),
            _ => localizer.Format("Install_Error_GenericDeployment", hresult, message),
        };
    }

    private static string? GetFriendlyExtendedError(int extendedHresult, ILocalizer localizer)
    {
        const int ERROR_FILE_CORRUPT = unchecked((int)0x80070570);
        const int ERROR_NOT_FOUND = unchecked((int)0x80070490);
        const int ERROR_INVALID_MANIFEST = unchecked((int)0x80080204);
        const int ERROR_CORRUPT_CONTENT = unchecked((int)0x80080206);
        const int ERROR_NOT_SIGNED = unchecked((int)0x800B0100);
        const int ERROR_UNTRUSTED_ROOT = unchecked((int)0x800B0109);
        const int ERROR_SIGNATURE_INVALID = unchecked((int)0x800B010A);
        const int ERROR_ACCESS_DENIED = unchecked((int)0x80070005);
        const int ERROR_NOT_SUPPORTED = unchecked((int)0x80070032);
        const int ERROR_PACKAGE_RESTRICTED = unchecked((int)0x80073CFF);

        return extendedHresult switch
        {
            ERROR_FILE_CORRUPT or ERROR_CORRUPT_CONTENT => localizer.Get("Install_Error_PackageCorrupt"),
            ERROR_NOT_FOUND => localizer.Get("Install_Error_MissingDependency"),
            ERROR_INVALID_MANIFEST => localizer.Get("Install_Error_InvalidManifest"),
            ERROR_NOT_SIGNED => localizer.Get("Install_Error_NotSigned"),
            ERROR_UNTRUSTED_ROOT => localizer.Get("Install_Error_UntrustedRoot"),
            ERROR_SIGNATURE_INVALID => localizer.Get("Install_Error_SignatureInvalid"),
            ERROR_ACCESS_DENIED => localizer.Format("Install_Error_AccessDenied", ""),
            ERROR_NOT_SUPPORTED => localizer.Get("Install_Error_NotSupported"),
            ERROR_PACKAGE_RESTRICTED => localizer.Get("Install_Error_SignatureVerificationHint"),
            _ => null,
        };
    }
}
