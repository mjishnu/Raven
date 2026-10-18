namespace Raven.Core.Installation;

/// <summary>What to do when the app being installed or updated is currently running.</summary>
public enum InstallPolicy
{
    /// <summary>Close running instances so the update applies now (interactive installs).</summary>
    ForceShutdown,

    /// <summary>Never close running apps; stage the update and register it when the app is next started.</summary>
    DeferIfInUse,
}
