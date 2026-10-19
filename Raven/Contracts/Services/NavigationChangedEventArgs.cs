namespace Raven.Contracts.Services;

public sealed class NavigationChangedEventArgs(string pageKey) : EventArgs
{
    public string PageKey { get; } = pageKey;
}
