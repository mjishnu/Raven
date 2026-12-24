namespace Raven.Core.Settings;

public interface IProxyService
{
    ProxyConfig Current { get; }

    Task InitializeAsync();

    /// <exception cref="FormatException">The custom proxy URL is missing or invalid.</exception>
    Task SetAsync(ProxyConfig config);

    Task ResetToDefaultAsync();
}
