namespace Raven.Core.Installation;

public enum CustomInstallError
{
    FolderExists,
    NoCompatibleArch,
    ManifestMissing,
    ExecutableNotFound,
    Generic,
}

/// <summary>A loose install failed for a reason the user can act on. The message is plain English.</summary>
public sealed class CustomInstallException(CustomInstallError reason, string message, string? folderName = null)
    : Exception(message)
{
    public CustomInstallError Reason { get; } = reason;

    public string? FolderName { get; } = folderName;
}
