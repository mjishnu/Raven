using System.Runtime.InteropServices;

namespace Raven.Helpers;

/// <summary>Localized, user-facing text for install failures.</summary>
public static class InstallErrorMessages
{
    public static string GetFriendlyErrorMessage(Exception exception) =>
        exception switch
        {
            PackageDeploymentException pde => GetFriendlyMsixError(pde.OuterHResult, pde.Message, pde.ExtendedHResult),
            UnauthorizedAccessException ua => "Install_Error_AccessDenied".GetLocalizedFormat(ua.Message),
            _ when DeploymentErrors.TryGetDeploymentCOMException(exception) is COMException com =>
                GetFriendlyMsixError(com.HResult, exception.Message),
            _ => exception.Message,
        };

    private static string GetFriendlyMsixError(int hresult, string message, int? extendedHresult = null)
    {
        const int ERROR_DEPLOYMENT_IN_PROGRESS = unchecked((int)0x80073D01);
        const int ERROR_INVALID_PACKAGE = unchecked((int)0x80073CF3);
        const int ERROR_PACKAGE_NOT_FOUND = unchecked((int)0x80073CFA);
        const int ERROR_DEPLOYMENT_FAILURE = unchecked((int)0x80073CF9);
        const int ERROR_PACKAGE_RESTRICTED = unchecked((int)0x80073CFF);

        return hresult switch
        {
            DeploymentErrors.ERROR_INSTALL_CONFLICTING_PACKAGE => "Install_Error_ConflictingVersion".GetLocalized(),
            ERROR_DEPLOYMENT_IN_PROGRESS => "Install_Error_DeploymentInProgress".GetLocalized(),
            ERROR_INVALID_PACKAGE => "Install_Error_InvalidPackage".GetLocalized(),
            ERROR_PACKAGE_NOT_FOUND => "Install_Error_PackageNotFound".GetLocalized(),
            ERROR_PACKAGE_RESTRICTED => "Install_Error_SignatureVerificationHint".GetLocalized(),
            ERROR_DEPLOYMENT_FAILURE => "Install_Error_DeploymentFailure".GetLocalizedFormat(
                extendedHresult is { } extended ? GetFriendlyExtendedError(extended) ?? "" : ""
            ).Trim(),
            DeploymentErrors.ERROR_PACKAGED_SERVICE_REQUIRES_ADMIN => "Install_Error_AdminRequired".GetLocalized(),
            _ => "Install_Error_GenericDeployment".GetLocalizedFormat(hresult, message),
        };
    }

    private static string? GetFriendlyExtendedError(int extendedHresult)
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
            ERROR_FILE_CORRUPT or ERROR_CORRUPT_CONTENT => "Install_Error_PackageCorrupt".GetLocalized(),
            ERROR_NOT_FOUND => "Install_Error_MissingDependency".GetLocalized(),
            ERROR_INVALID_MANIFEST => "Install_Error_InvalidManifest".GetLocalized(),
            ERROR_NOT_SIGNED => "Install_Error_NotSigned".GetLocalized(),
            ERROR_UNTRUSTED_ROOT => "Install_Error_UntrustedRoot".GetLocalized(),
            ERROR_SIGNATURE_INVALID => "Install_Error_SignatureInvalid".GetLocalized(),
            ERROR_ACCESS_DENIED => "Install_Error_AccessDenied".GetLocalizedFormat(""),
            ERROR_NOT_SUPPORTED => "Install_Error_NotSupported".GetLocalized(),
            ERROR_PACKAGE_RESTRICTED => "Install_Error_SignatureVerificationHint".GetLocalized(),
            _ => null,
        };
    }
}
