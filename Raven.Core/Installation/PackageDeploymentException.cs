namespace Raven.Core.Installation;

/// <summary>
/// A deployment failure with the deployment engine's own error text as the message. The app turns
/// the HRESULTs into localized text when it shows the error.
/// </summary>
public class PackageDeploymentException(int outerHResult, int? extendedHResult, string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException)
{
    public int OuterHResult { get; } = outerHResult;

    public int? ExtendedHResult { get; } = extendedHResult;
}
