using CommunityToolkit.Mvvm.ComponentModel;
using Raven.Core.Downloads;
using Raven.Contracts.Services;

namespace Raven.Models;

[WinRT.GeneratedBindableCustomProperty]
public partial class UpdateItem(ILocalizer localizer) : ObservableObject
{
    // A record can be reused for a retry before an older UI completion is dispatched.
    internal object? BatchAttempt { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsQueued), nameof(IsJobProgressVisible))]
    public partial DownloadItem? Job { get; set; }

    [ObservableProperty]
    public partial string PackageFamilyName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ProductId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PublisherName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string InstalledVersion { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StoreVersion { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? RevisionId { get; set; }

    [ObservableProperty]
    public partial bool IsBundle { get; set; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public string? InstalledArchRid { get; init; }

    public string? LogoUrl
    {
        get;
        set => SetProperty(ref field, string.IsNullOrEmpty(value) ? null : value);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(IsVersionVisible), nameof(IsProgressVisible), nameof(IsCheckboxEnabled), nameof(IsCancelButtonVisible), nameof(IsQueued), nameof(IsJobProgressVisible))]
    public partial DownloadStatus? Status { get; set; }

    public double Progress
    {
        get;
        set
        {
            var previous = (int)field;
            field = value;
            if (previous != (int)value) OnPropertyChanged();
        }
    }

    public string StatusText => Status switch
    {
        null => string.Empty,
        DownloadStatus.Pending => localizer.Get("Status_Pending"),
        DownloadStatus.Downloading => localizer.Get("Status_Downloading"),
        DownloadStatus.Installing => localizer.Get("Status_Installing"),
        DownloadStatus.PendingRestart => localizer.Get("Status_PendingRestart"),
        DownloadStatus.Completed => localizer.Get("Status_Updated"),
        DownloadStatus.Cancelling => localizer.Get("Status_Cancelling"),
        DownloadStatus.Failed => localizer.Get("Status_Failed"),
        DownloadStatus.Cancelled => localizer.Get("Status_Cancelled"),
        _ => string.Empty,
    };

    /// <summary>True when the version text row should be visible (no active download).</summary>
    public bool IsVersionVisible => Status is null
        or DownloadStatus.PendingRestart
        or DownloadStatus.Completed
        or DownloadStatus.Failed
        or DownloadStatus.Cancelled;

    /// <summary>True when the progress row should be visible (active download).</summary>
    public bool IsProgressVisible => Status is
        DownloadStatus.Pending
        or DownloadStatus.Downloading
        or DownloadStatus.Installing
        or DownloadStatus.Cancelling;

    public bool IsQueued => IsProgressVisible && Job is null;
    public bool IsJobProgressVisible => IsProgressVisible && Job is not null;

    /// <summary>True when the checkbox can be interacted with (item is not currently being updated).</summary>
    public bool IsCheckboxEnabled => !IsProgressVisible && Status != DownloadStatus.PendingRestart;

    /// <summary>True when the cancel button should be shown (active but not yet cancelling).</summary>
    public bool IsCancelButtonVisible => Status is
        DownloadStatus.Pending
        or DownloadStatus.Downloading
        or DownloadStatus.Installing;

}
