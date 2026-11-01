using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using StoreListings.Library;
using Windows.Security.Credentials;

namespace Raven.Core.Settings;

public enum ProxyMode
{
    /// <summary>The Windows proxy settings (or the <c>HTTP(S)_PROXY</c> environment variables).</summary>
    System,
    None,
    Custom,
}

/// <param name="Url">A custom proxy such as <c>http://host:8080</c> or <c>socks5://host:1080</c>; see <see cref="ProxyManager.SupportedSchemes"/>.</param>
public sealed record ProxyConfig(ProxyMode Mode, string? Url = null, string? Username = null, string? Password = null)
{
    // Keep the password out of logs.
    public override string ToString() => $"{Mode} {Url}";
}

/// <summary>
/// The proxy every Raven request goes through: Store and FE3 queries, package downloads and the
/// GitHub update check (their clients use <see cref="ProxyManager.SharedProxy"/>). A change applies
/// from the next request. The password is kept in the Windows Credential Locker, not the settings file.
/// </summary>
public sealed partial class ProxyService(ISettingsStore settings, ILogger<ProxyService> logger) : IProxyService
{
    private const string VaultResource = "Raven proxy";

    public ProxyConfig Current { get; private set; } = new(ProxyMode.System);

    public async Task InitializeAsync()
    {
        var mode = Enum.TryParse<ProxyMode>(await settings.GetAsync(RavenSettings.ProxyMode).ConfigureAwait(false), out var saved) && Enum.IsDefined(saved)
            ? saved
            : ProxyMode.System;
        var username = await settings.GetAsync(RavenSettings.ProxyUsername).ConfigureAwait(false);
        var config = new ProxyConfig(mode, await settings.GetAsync(RavenSettings.ProxyUrl).ConfigureAwait(false), username, ReadPassword(username));
        try
        {
            config = Normalize(config);
        }
        catch (FormatException error)
        {
            LogInvalidSavedProxy(error);
            config = config with { Mode = ProxyMode.System };
        }
        Apply(config);
        Current = config;
    }

    /// <summary>Saves and applies <paramref name="config"/>; <see cref="Current"/> is it, normalized.</summary>
    /// <exception cref="FormatException">The custom proxy URL is missing or invalid.</exception>
    public async Task SetAsync(ProxyConfig config)
    {
        config = Normalize(config);

        await settings.SetAsync(RavenSettings.ProxyMode, config.Mode.ToString()).ConfigureAwait(false);
        await settings.SetAsync(RavenSettings.ProxyUrl, config.Url).ConfigureAwait(false);
        await settings.SetAsync(RavenSettings.ProxyUsername, config.Username).ConfigureAwait(false);
        SavePassword(config.Username, config.Password);

        Apply(config);
        Current = config;
    }

    public Task ResetToDefaultAsync() => SetAsync(new ProxyConfig(ProxyMode.System));

    /// <summary>
    /// Trims the fields and, for <see cref="ProxyMode.Custom"/>, checks the URL with
    /// <see cref="ProxyManager.TryParseProxyUri"/> and saves it as <c>scheme://host:port</c>; a
    /// <c>user:password@</c> in it becomes the credentials unless a user name was typed.
    /// </summary>
    /// <exception cref="FormatException">The custom proxy URL is missing or invalid.</exception>
    public static ProxyConfig Normalize(ProxyConfig config)
    {
        var username = NullIfBlank(config.Username);
        config = config with { Url = NullIfBlank(config.Url), Username = username, Password = username is null ? null : config.Password };
        if (config.Mode != ProxyMode.Custom)
            return config;

        // The URL may hold a password, so it stays out of the message.
        if (!ProxyManager.TryParseProxyUri(config.Url, out var address, out var urlCredentials))
            throw new FormatException("Not a supported proxy URL.");
        if (username is null && NullIfBlank(urlCredentials?.UserName) is { } urlUsername)
            config = config with { Username = urlUsername, Password = NullIfEmpty(urlCredentials!.Password) };
        return config with { Url = address.GetLeftPart(UriPartial.Authority) };
    }

    /// <summary>Points <see cref="ProxyManager"/> at a normalized <paramref name="config"/>.</summary>
    internal static void Apply(ProxyConfig config)
    {
        switch (config.Mode)
        {
            case ProxyMode.None:
                ProxyManager.UseDirect();
                break;
            case ProxyMode.Custom:
                ProxyManager.SetProxy(config.Url!, config.Username is null ? null : new NetworkCredential(config.Username, config.Password));
                break;
            default:
                ProxyManager.UseSystemProxy();
                break;
        }
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private string? ReadPassword(string? username)
    {
        if (string.IsNullOrEmpty(username))
            return null;
        try
        {
            var credential = new PasswordVault().Retrieve(VaultResource, username);
            credential.RetrievePassword();
            return credential.Password;
        }
        catch (COMException) // Not found
        {
            return null;
        }
        catch (Exception error)
        {
            LogPasswordReadFailed(error);
            return null;
        }
    }

    private static void SavePassword(string? username, string? password)
    {
        var vault = new PasswordVault();
        IReadOnlyList<PasswordCredential> saved;
        try { saved = vault.FindAllByResource(VaultResource); }
        catch (COMException) { saved = []; } // None saved
        foreach (var credential in saved)
            vault.Remove(credential);

        if (!string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password))
            vault.Add(new PasswordCredential(VaultResource, username, password));
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "The saved proxy is invalid; using the system proxy")]
    private partial void LogInvalidSavedProxy(Exception error);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Couldn't read the proxy password")]
    private partial void LogPasswordReadFailed(Exception error);
}
