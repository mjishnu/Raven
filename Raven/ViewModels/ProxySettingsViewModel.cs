using System.Globalization;
using System.Net;
using System.Net.Sockets;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Helpers;
using StoreListings.Library;

namespace Raven.ViewModels;

/// <summary>
/// System and No proxy apply as soon as they are picked; a custom proxy applies on Save, so a
/// half-typed address is never used. The custom proxy is edited as type, host and port and saved
/// as one URL; a full URL or <c>host:port</c> pasted into Host is used as is.
/// </summary>
public sealed partial class ProxySettingsViewModel : ObservableObject
{
    // In TypeNames order.
    private static readonly List<string> s_schemes = [.. ProxyManager.SupportedSchemes];

    private readonly IProxyService _proxy;
    private readonly ILocalizer _localizer;
    private readonly ILogger<ProxySettingsViewModel> _logger;
    private bool _showing;
    private int _editRevision;
    private int _saveRevision;
    private int _refreshRevision;
    private ProxyConfig _shown = new(ProxyMode.System);

    internal Task PendingSave { get; private set; } = Task.CompletedTask;

    public ProxySettingsViewModel(IProxyService proxy, ILocalizer localizer, ILogger<ProxySettingsViewModel> logger)
    {
        _proxy = proxy;
        _localizer = localizer;
        _logger = logger;
        // In ProxyMode order.
        ModeNames =
        [
            localizer.Get("Settings_ProxyMode_System"),
            localizer.Get("Settings_ProxyMode_None"),
            localizer.Get("Settings_ProxyMode_Custom"),
        ];
        ShowSaved(proxy.Current);
    }

    public List<string> ModeNames { get; }
    /// <summary>Every proxy type .NET supports, in <see cref="ProxyManager.SupportedSchemes"/> order.</summary>
    public List<string> TypeNames { get; } = s_schemes.Select(s => s == "socks4a" ? "SOCKS4a" : s.ToUpperInvariant()).ToList();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsCustom)), NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial int SelectedModeIndex { get; set; }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial int SelectedTypeIndex { get; set; }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial string Host { get; set; } = string.Empty;

    /// <summary>NaN while empty (NumberBox's empty value).</summary>
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial double Port { get; set; } = double.NaN;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial string Username { get; set; } = string.Empty;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial string Password { get; set; } = string.Empty;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorMessage { get; private set; }

    public bool IsCustom => SelectedModeIndex == (int)ProxyMode.Custom;
    public bool HasError => ErrorMessage is not null;

    private ProxyConfig Edited => new((ProxyMode)SelectedModeIndex, BuildUrl(), Username, Password);

    public void Refresh()
    {
        ++_refreshRevision;
        ++_editRevision;
        ErrorMessage = null;
        ShowSaved(_proxy.Current);
        SaveCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedModeIndexChanged(int value)
    {
        if (_showing)
            return;

        OnEdited();
        ErrorMessage = null;
        if (!IsCustom && Enum.IsDefined((ProxyMode)value))
            _ = SaveAsync().RunAndLog(_logger, "Save proxy mode");
    }

    partial void OnSelectedTypeIndexChanged(int value) => OnEdited();
    partial void OnHostChanged(string value) => OnEdited();
    partial void OnPortChanged(double value) => OnEdited();
    partial void OnUsernameChanged(string value) => OnEdited();
    partial void OnPasswordChanged(string value) => OnEdited();

    private void OnEdited()
    {
        if (!_showing)
            ++_editRevision;
    }

    private bool CanSave() => IsCustom && Edited != _shown;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private Task SaveAsync() =>
        PendingSave = ApplyAsync(PendingSave, Edited, ++_saveRevision, _editRevision, _refreshRevision);

    private async Task ApplyAsync(Task previousSave, ProxyConfig config, int revision, int editRevision, int refreshRevision)
    {
        await previousSave;
        try
        {
            // A reset refresh invalidates any older requests still waiting to enter the service.
            if (refreshRevision != _refreshRevision)
                return;

            await _proxy.SetAsync(config);
            _shown = _proxy.Current;
            if (revision == _saveRevision && editRevision == _editRevision && refreshRevision == _refreshRevision)
            {
                ErrorMessage = null;
                ShowSaved(_proxy.Current);
            }
        }
        catch (FormatException)
        {
            if (revision == _saveRevision && editRevision == _editRevision && refreshRevision == _refreshRevision)
                ErrorMessage = _localizer.Get("Settings_ProxyInvalidUrl");
        }
        catch (Exception error)
        {
            _logger.LogError(error, "Failed to save the proxy");
            if (revision == _saveRevision && editRevision == _editRevision && refreshRevision == _refreshRevision)
                ErrorMessage = _localizer.Get("Settings_ProxySaveFailed");
        }
        finally
        {
            SaveCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>The URL for the fields; without a port the type's default is used.</summary>
    private string? BuildUrl()
    {
        var host = Host.Trim();
        if (host.Length == 0)
            return null;
        if (host.Contains("://", StringComparison.Ordinal))
            return host;
        var scheme = s_schemes[Math.Clamp(SelectedTypeIndex, 0, s_schemes.Count - 1)];
        if (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
            host = $"[{ip}]";
        else if (host.Contains(':')) // A pasted host:port
            return $"{scheme}://{host}";
        return double.IsNaN(Port) ? $"{scheme}://{host}" : $"{scheme}://{host}:{((int)Port).ToString(CultureInfo.InvariantCulture)}";
    }

    private void ShowSaved(ProxyConfig config)
    {
        _showing = true;
        try
        {
            SelectedModeIndex = (int)config.Mode;
            if (Uri.TryCreate(config.Url, UriKind.Absolute, out var uri) && s_schemes.IndexOf(uri.Scheme) is >= 0 and var type)
            {
                SelectedTypeIndex = type;
                Host = uri.Host;
                Port = uri.Port > 0 ? uri.Port : double.NaN;
            }
            else
            {
                SelectedTypeIndex = 0;
                Host = config.Url ?? string.Empty;
                Port = double.NaN;
            }
            Username = config.Username ?? string.Empty;
            Password = config.Password ?? string.Empty;
            _shown = Edited;
        }
        finally
        {
            _showing = false;
        }
    }
}
