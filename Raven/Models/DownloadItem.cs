using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using StoreListings.Library;
using Raven.Helpers;

namespace Raven.Models;

public enum DownloadStatus
{
    Pending = 0,
    Downloading = 1,
    Installing = 2,
    Failed = 4,
    Cancelling = 5,
    Cancelled = 6,
    Completed = 7,
}

// Bound with {Binding} in the Downloads/Updates item templates; this generates the
// property accessors that reflection used to provide (unavailable when trimmed/NativeAOT).
[WinRT.GeneratedBindableCustomProperty]
public partial class DownloadItem : INotifyPropertyChanged
{
    public sealed class DownloadedFile
    {
        public string Path { get; set; } = string.Empty;
        public string? Hash { get; set; }
        public bool IsMainPackage { get; set; }
    }

    public class PersistedInstallError
    {
        public string ExceptionType { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public int HResult { get; set; }
        public int InnerHResult { get; set; }
        public int? ExtendedHResult { get; set; }
    }

    public DateTime LastAccessedAt { get; set; } = DateTime.Now;

    private string? _storeVersion;
    public string? StoreVersion
    {
        get => _storeVersion;
        set
        {
            if (_storeVersion != value)
            {
                _storeVersion = value;
                OnPropertyChanged();
            }
        }
    }

    private string _productId = string.Empty;
    public string ProductId
    {
        get => _productId;
        set
        {
            if (_productId != value)
            {
                _productId = value;
                OnPropertyChanged();
            }
        }
    }

    private string? _revisionId;
    public string? RevisionId
    {
        get => _revisionId;
        set
        {
            if (_revisionId != value)
            {
                _revisionId = value;
                OnPropertyChanged();
            }
        }
    }

    private string _title = string.Empty;
    public string Title
    {
        get => _title;
        set
        {
            if (_title != value)
            {
                _title = value;
                OnPropertyChanged();
            }
        }
    }

    private string? _logoUrl;
    public string? LogoUrl
    {
        get => _logoUrl;
        set
        {
            if (_logoUrl != value)
            {
                _logoUrl = value;
                OnPropertyChanged();
            }
        }
    }

    private string _publisherName = string.Empty;
    public string PublisherName
    {
        get => _publisherName;
        set
        {
            if (_publisherName != value)
            {
                _publisherName = value;
                OnPropertyChanged();
            }
        }
    }

    private DownloadStatus _status = DownloadStatus.Pending;
    public DownloadStatus Status
    {
        get => _status;
        set
        {
            if (_status != value)
            {
                _status = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(IsActive));
            }
        }
    }

    private double _progress;

    [JsonIgnore]
    public double Progress
    {
        get => _progress;
        set
        {
            // Only fire PropertyChanged when the visible percentage changes (1% increments)
            int oldPercent = (int)_progress;
            int newPercent = (int)value;
            _progress = value;

            if (oldPercent != newPercent)
            {
                OnPropertyChanged();
            }
        }
    }

    public List<DownloadedFile> DownloadedFiles { get; set; } = [];

    [JsonIgnore]
    public bool IsActive => Status is DownloadStatus.Pending or DownloadStatus.Downloading
        or DownloadStatus.Installing or DownloadStatus.Cancelling;

    public InstallerType InstallerType { get; set; }

    /// <summary>
    /// True when the last user-initiated action for this item was "Download only".
    /// Persisted so Retry can repeat the correct action after an app restart.
    /// </summary>
    public bool WasDownloadOnly { get; set; }

    /// <summary>
    /// True when this item was started with the "bypass dependency filter" option.
    /// </summary>
    public bool IgnoreDependencyFilter { get; set; }

    /// <summary>
    /// True when the user requested to install dependencies separately.
    /// </summary>
    public bool InstallDependenciesSeparately { get; set; }

    public string? PackageFamilyName { get; set; }

    /// <summary>
    /// The root directory where files for this app are downloaded.
    /// Stores the full path.
    /// </summary>
    public string? DownloadPath { get; set; }

    // For storing the original product info to navigate back
    [JsonIgnore]
    public ProductData? ProductInfo { get; set; }

    public PersistedInstallError? PersistedError { get; set; }

    [JsonIgnore]
    public string FailureReason =>
        LastInstallError is { } error ? InstallErrorMessages.GetFriendlyErrorMessage(error) : string.Empty;

    /// <summary>
    /// The last install error, rebuilt from <see cref="PersistedError"/> on every read. The types
    /// and HRESULTs the install-failure dialog classifies by survive the round trip.
    /// </summary>
    [JsonIgnore]
    public Exception? LastInstallError
    {
        get => PersistedError is not { } err
            ? null
            : err.ExceptionType switch
            {
                nameof(COMException) => new COMException(err.Message, err.HResult),
                nameof(UnauthorizedAccessException) => new UnauthorizedAccessException(err.Message),
                nameof(PackageDeploymentException) => new PackageDeploymentException(
                    err.InnerHResult,
                    err.ExtendedHResult,
                    err.Message,
                    new COMException(err.Message, err.InnerHResult)
                ),
                nameof(InvalidOperationException) when err.InnerHResult != 0 =>
                    new InvalidOperationException(err.Message, new COMException(err.Message, err.InnerHResult)),
                nameof(InvalidOperationException) => new InvalidOperationException(err.Message),
                _ => new Exception(err.Message) { HResult = err.HResult },
            };
        set
        {
            PersistedError = value is null
                ? null
                : new PersistedInstallError
                {
                    ExceptionType = value.GetType().Name,
                    Message = value.Message,
                    HResult = value.HResult,
                    InnerHResult = value switch
                    {
                        PackageDeploymentException pde => pde.OuterHResult,
                        InvalidOperationException { InnerException: COMException inner } => inner.HResult,
                        _ => 0,
                    },
                    ExtendedHResult = (value as PackageDeploymentException)?.ExtendedHResult,
                };
            OnPropertyChanged(nameof(LastInstallError));
            OnPropertyChanged(nameof(FailureReason));
        }
    }

    /// <summary>
    /// True when this download was initiated by the Updates page bulk-update flow.
    /// Used to show the appropriate error dialog on failure (retry vs force-install).
    /// </summary>
    [JsonIgnore]
    public bool IsFromUpdateFlow { get; set; }

    private string? _statusTextOverride;

    [JsonIgnore]
    public string? StatusTextOverride
    {
        get => _statusTextOverride;
        set
        {
            if (_statusTextOverride != value)
            {
                _statusTextOverride = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    [JsonIgnore]
    public string StatusText =>
        Status switch
        {
            DownloadStatus.Pending => !string.IsNullOrWhiteSpace(StatusTextOverride)
                ? StatusTextOverride
                : "Status_Pending".GetLocalized(),
            DownloadStatus.Downloading => !string.IsNullOrWhiteSpace(StatusTextOverride)
                ? StatusTextOverride
                : "Status_Downloading".GetLocalized(),
            DownloadStatus.Installing => !string.IsNullOrWhiteSpace(StatusTextOverride)
                ? StatusTextOverride
                : "Status_Installing".GetLocalized(),
            DownloadStatus.Completed => "Status_Completed".GetLocalized(),
            DownloadStatus.Cancelling => !string.IsNullOrWhiteSpace(StatusTextOverride)
                ? StatusTextOverride
                : "Status_Cancelling".GetLocalized(),
            DownloadStatus.Failed => "Status_Failed".GetLocalized(),
            DownloadStatus.Cancelled => "Status_Cancelled".GetLocalized(),
            _ => "Status_Unknown".GetLocalized(),
        };

    // Stores the full details text (e.g., "45% • 500 MB / 1.2 GB") for display.
    // Updated by DownloadItemJobReporter; survives page navigation.
    private string _displayDetailsText = string.Empty;

    [JsonIgnore]
    public string DisplayDetailsText
    {
        get => _displayDetailsText;
        set
        {
            if (_displayDetailsText != value)
            {
                _displayDetailsText = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string propertyName = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
