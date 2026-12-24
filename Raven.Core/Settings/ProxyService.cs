using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using StoreListings.Library;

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
    public override string ToString() => $"{Mode} {ProxyService.StripUrlCredentials(Url, out _)}";
}

/// <summary>
/// The proxy every Raven request goes through: Store and FE3 queries, package downloads and the
/// GitHub update check (their clients use <see cref="ProxyManager.SharedProxy"/>). A change applies
/// from the next request. The password is kept in the Windows Credential Locker, not the settings file.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The singleton semaphore never creates a wait handle; disposal can race pending saves at shutdown.")]
public sealed partial class ProxyService : IProxyService
{
    private readonly ISettingsStore _settings;
    private readonly ILogger<ProxyService> _logger;
    private readonly IProxyCredentials _credentials;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _credentialKey;
    private string? _backupCredentialKey;
    private bool _initialized;

    public ProxyService(ISettingsStore settings, ILogger<ProxyService> logger)
        : this(settings, logger, new ProxyCredentials()) { }

    internal ProxyService(ISettingsStore settings, ILogger<ProxyService> logger, IProxyCredentials credentials)
    {
        _settings = settings;
        _logger = logger;
        _credentials = credentials;
    }

    public ProxyConfig Current { get; private set; } = new(ProxyMode.System);

    public async Task InitializeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await InitializeCoreAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task InitializeCoreAsync()
    {
        if (_initialized) return;
        var saved = await _settings.GetAsync(RavenSettings.Proxy).ConfigureAwait(false);
        ProxyConfig config;
        if (saved is not null)
        {
            _credentialKey = saved.CredentialKey;
            _backupCredentialKey = saved.BackupCredentialKey;
            config = new(Enum.IsDefined(saved.Mode) ? saved.Mode : ProxyMode.System,
                saved.Url, saved.Username, ReadPassword(_credentialKey));
        }
        else
        {
            var mode = Enum.TryParse<ProxyMode>(await _settings.GetAsync(RavenSettings.ProxyMode).ConfigureAwait(false), out var legacyMode) && Enum.IsDefined(legacyMode)
                ? legacyMode : ProxyMode.System;
            var username = await _settings.GetAsync(RavenSettings.ProxyUsername).ConfigureAwait(false);
            _credentialKey = username;
            config = new(mode, await _settings.GetAsync(RavenSettings.ProxyUrl).ConfigureAwait(false), username, ReadPassword(username));
        }
        try
        {
            config = Normalize(config);
        }
        catch (FormatException error)
        {
            LogInvalidSavedProxy(error);
            config = Normalize(config with { Mode = ProxyMode.System });
        }
        Apply(config);
        Current = config;
        _initialized = true;
    }

    /// <summary>Saves and applies <paramref name="config"/>; <see cref="Current"/> is it, normalized.</summary>
    /// <exception cref="FormatException">The custom proxy URL is missing or invalid.</exception>
    public async Task SetAsync(ProxyConfig config)
    {
        config = Normalize(config);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await InitializeCoreAsync().ConfigureAwait(false);
            // Checkpoint the previous configuration without legacy fields before replacing it.
            // The second atomic write then backs up a sanitized, still-authenticated configuration.
            // Initialization remains read-only, and a failed second write leaves this checkpoint active.
            var previous = Normalize(Current);
            var reusableKey = !string.IsNullOrEmpty(previous.Password) && _credentialKey is not null
                && string.Equals(previous.Password, ReadPassword(_credentialKey), StringComparison.Ordinal)
                    ? _credentialKey : null;
            await SaveCoreAsync(previous, reusableKey).ConfigureAwait(false);
            await SaveCoreAsync(config).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task SaveCoreAsync(ProxyConfig config, string? reusableKey = null)
    {
        var previousKey = _credentialKey;
        var expiredKey = _backupCredentialKey;
        var nextKey = config.Username is not null && !string.IsNullOrEmpty(config.Password)
            ? reusableKey ?? "credential-" + Guid.NewGuid().ToString("N") : null;
        var createdCredential = nextKey is not null && !string.Equals(nextKey, reusableKey, StringComparison.Ordinal);
        var reusedCurrentKey = nextKey is not null && string.Equals(nextKey, previousKey, StringComparison.Ordinal);
        // A checkpoint that reuses its key defers older-key retirement until the requested save commits.
        var backupKey = reusedCurrentKey ? expiredKey : previousKey;
        try
        {
            // Never overwrite the currently referenced password before the atomic commit.
            if (createdCredential) _credentials.Save(nextKey!, config.Password!);
            await _settings.SetAsync(RavenSettings.Proxy,
                new SavedProxySettings(config.Mode, config.Url, config.Username, nextKey, backupKey)).ConfigureAwait(false);
        }
        catch
        {
            if (createdCredential) RemoveCredential(nextKey);
            throw;
        }

        Apply(config);
        Current = config;
        _credentialKey = nextKey;
        _backupCredentialKey = backupKey;
        // The atomic settings replacement retains the previous configuration in .backup.
        // Keep its password too; only the older backup key is now safe to retire.
        if (!reusedCurrentKey && !string.Equals(expiredKey, previousKey, StringComparison.Ordinal)
            && !string.Equals(expiredKey, nextKey, StringComparison.Ordinal))
            RemoveCredential(expiredKey);
    }

    public Task ResetToDefaultAsync() => SetAsync(new ProxyConfig(ProxyMode.System));

    /// <summary>
    /// Trims the fields and moves URL userinfo into the credential fields in every mode,
    /// unless a user name was typed. For <see cref="ProxyMode.Custom"/>, checks the URL with
    /// <see cref="ProxyManager.TryParseProxyUri"/> and saves it as <c>scheme://host:port</c>.
    /// </summary>
    /// <exception cref="FormatException">The custom proxy URL is missing or invalid.</exception>
    public static ProxyConfig Normalize(ProxyConfig config)
    {
        var username = NullIfBlank(config.Username);
        var originalUrl = NullIfBlank(config.Url);
        var url = StripUrlCredentials(originalUrl, out var urlCredentials);
        config = config with { Url = url, Username = username, Password = username is null ? null : NullIfEmpty(config.Password) };
        if (username is null && NullIfBlank(urlCredentials?.UserName) is { } urlUsername)
            config = config with { Username = urlUsername, Password = NullIfEmpty(urlCredentials!.Password) };
        if (config.Mode != ProxyMode.Custom)
            return config;

        // The URL may hold a password, so it stays out of the message.
        if (!ProxyManager.TryParseProxyUri(originalUrl, out var address, out _))
            throw new FormatException("Not a supported proxy URL.");
        return config with { Url = address.GetLeftPart(UriPartial.Authority) };
    }

    internal static string? StripUrlCredentials(string? url, out NetworkCredential? credentials)
    {
        credentials = null;
        if (string.IsNullOrEmpty(url))
            return url;
        url = url.Trim();

        // In this proxy-only field, a malformed draft may have unescaped /, ? or #
        // in its password. Treat everything through the last @ as potential userinfo.
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        var authorityStart = schemeEnd >= 0 && Uri.CheckSchemeName(url[..schemeEnd]) ? schemeEnd + 3 : 0;
        if (authorityStart == 0 && url.StartsWith("//", StringComparison.Ordinal))
            authorityStart = 2;
        var at = url.LastIndexOf('@');
        if (at < authorityStart)
            return url;

        var userInfo = url[authorityStart..at];
        var separator = userInfo.IndexOf(':');
        credentials = separator < 0
            ? new NetworkCredential(Uri.UnescapeDataString(userInfo), string.Empty)
            : new NetworkCredential(Uri.UnescapeDataString(userInfo[..separator]), Uri.UnescapeDataString(userInfo[(separator + 1)..]));
        return url[..authorityStart] + url[(at + 1)..];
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

    private string? ReadPassword(string? key)
    {
        if (string.IsNullOrEmpty(key))
            return null;
        try
        {
            return _credentials.Read(key);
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

    private void RemoveCredential(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        try { _credentials.Remove(key); }
        catch (COMException error) when (error.HResult == unchecked((int)0x80070490)) { } // Already absent.
        catch (Exception error) { LogPasswordCleanupFailed(error); }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "The saved proxy is invalid; using the system proxy")]
    private partial void LogInvalidSavedProxy(Exception error);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Couldn't read the proxy password")]
    private partial void LogPasswordReadFailed(Exception error);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Couldn't remove an unused proxy password")]
    private partial void LogPasswordCleanupFailed(Exception error);
}
