using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Raven.Helpers;

namespace Raven.ViewModels;

/// <summary>The Notifications section. A failed save shows the saved values again, with an error.</summary>
public sealed partial class NotificationSettingsViewModel : ObservableObject
{
    private readonly NotificationSettingsService _notifications;
    private readonly ILogger<NotificationSettingsViewModel> _logger;
    private bool _showing;
    private int _editRevision;

    internal Task PendingSave { get; private set; } = Task.CompletedTask;

    public NotificationSettingsViewModel(NotificationSettingsService notifications, ILogger<NotificationSettingsViewModel> logger)
    {
        _notifications = notifications;
        _logger = logger;
        Refresh();
    }

    [ObservableProperty]
    public partial bool AppInstalls { get; set; }

    [ObservableProperty]
    public partial bool AutomaticUpdates { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ErrorMessage))]
    public partial bool HasError { get; private set; }

    public string ErrorMessage => HasError ? "Settings_PreferenceSaveFailed".GetLocalized() : string.Empty;

    public void Refresh()
    {
        ++_editRevision;
        HasError = false;
        _showing = true;
        try
        {
            AppInstalls = _notifications.Current.AppInstalls;
            AutomaticUpdates = _notifications.Current.AutomaticUpdates;
        }
        finally
        {
            _showing = false;
        }
    }

    partial void OnAppInstallsChanged(bool value) => Save(s => s with { AppInstalls = value });

    partial void OnAutomaticUpdatesChanged(bool value) => Save(s => s with { AutomaticUpdates = value });

    private void Save(Func<NotificationSettings, NotificationSettings> change)
    {
        if (_showing)
            return;
        HasError = false;
        PendingSave = Task.WhenAll(PendingSave, SaveAsync(change, ++_editRevision));
    }

    private async Task SaveAsync(Func<NotificationSettings, NotificationSettings> change, int revision)
    {
        try { await _notifications.UpdateAsync(change); }
        catch (Exception error)
        {
            _logger.LogError(error, "Failed to save the notification settings");
            // A newer edit's save is still running; it shows the result.
            if (revision != _editRevision)
                return;
            Refresh();
            HasError = true;
        }
    }
}
