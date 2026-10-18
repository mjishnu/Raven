namespace Raven.Core.Installation;

/// <summary>How a successful package deployment ended.</summary>
public enum InstallOutcome
{
    /// <summary>The new version is registered and runs from now on.</summary>
    Registered,

    /// <summary>
    /// The app was in use, so the new version is staged and registers when the app next starts
    /// (<see cref="InstallPolicy.DeferIfInUse"/>).
    /// </summary>
    RegistrationDeferred,
}
