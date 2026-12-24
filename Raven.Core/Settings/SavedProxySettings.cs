namespace Raven.Core.Settings;

// One atomic settings value. Passwords live only in Credential Locker. The previous key
// remains recoverable with the settings backup until the next successful proxy save.
internal sealed record SavedProxySettings(ProxyMode Mode, string? Url, string? Username,
    string? CredentialKey, string? BackupCredentialKey = null);
