using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Raven.Core.Downloads;
using Raven.Core.Installation;
using Raven.Contracts.Services;
using Raven.Helpers;
using StoreListings.Library;

namespace Raven.Models;

// Bound with {Binding} in the Downloads/Updates item templates; this generates the
// property accessors that reflection used to provide (unavailable when trimmed/NativeAOT).
[WinRT.GeneratedBindableCustomProperty]
public partial class DownloadItem(ILocalizer localizer) : INotifyPropertyChanged
{
    internal ILocalizer Localizer { get; } = localizer;

    public DateTime LastAccessedAt { get; set; } = DateTime.UtcNow;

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
                OnPropertyChanged(nameof(IsProgressVisible));
                OnPropertyChanged(nameof(IsVersionVisible));
                OnPropertyChanged(nameof(IsProgressIndeterminate));
                OnPropertyChanged(nameof(IsCancelButtonVisible));
            }
        }
    }

    private double _progress;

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
    public ProductData? ProductInfo { get; set; }

    private InstallFailureInfo? _persistedError;
    private Exception? _lastInstallError;
    public InstallFailureInfo? PersistedError
    {
        get => _persistedError;
        set
        {
            _persistedError = value;
            _lastInstallError = value?.ToException();
            OnPropertyChanged(nameof(LastInstallError));
            OnPropertyChanged(nameof(FailureReason));
        }
    }

    public string FailureReason =>
        LastInstallError is { } error ? InstallErrorMessages.GetFriendlyErrorMessage(error, Localizer) : string.Empty;

    /// <summary>
    /// The last install error, restored once from <see cref="PersistedError"/>. The types
    /// and HRESULTs the install-failure dialog classifies by survive the round trip.
    /// </summary>
    public Exception? LastInstallError
    {
        get => _lastInstallError;
        set
        {
            PersistedError = value is null
                ? null
                : new InstallFailureInfo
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
    public bool IsFromUpdateFlow { get; set; }

    private bool _isResolving;
    public bool IsResolving
    {
        get => _isResolving;
        set { if (_isResolving != value) { _isResolving = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusText)); } }
    }

    private int _fileIndex;
    public int FileIndex
    {
        get => _fileIndex;
        set { if (_fileIndex != value) { _fileIndex = value; OnPropertyChanged(nameof(StatusText)); } }
    }

    private int _fileCount;
    public int FileCount
    {
        get => _fileCount;
        set { if (_fileCount != value) { _fileCount = value; OnPropertyChanged(nameof(StatusText)); } }
    }

    public bool IsProgressVisible => IsActive;
    public bool IsVersionVisible => !IsActive;
    public bool IsProgressIndeterminate => Status is DownloadStatus.Pending or DownloadStatus.Cancelling;
    public bool IsCancelButtonVisible => Status is DownloadStatus.Pending or DownloadStatus.Downloading or DownloadStatus.Installing;

    public string StatusText =>
        Status switch
        {
            DownloadStatus.Pending when IsResolving => Localizer.Get("Download_Status_Fetching"),
            DownloadStatus.Pending => Localizer.Get("Status_Pending"),
            DownloadStatus.Downloading when FileCount > 0 => Localizer.Format("Download_Status_DownloadingFiles",
                FileIndex, FileCount, FileCount == 1 ? Localizer.Get("Download_File") : Localizer.Get("Download_Files")),
            DownloadStatus.Downloading => Localizer.Get("Status_Downloading"),
            DownloadStatus.Installing => Localizer.Get("Status_Installing"),
            DownloadStatus.PendingRestart => Localizer.Get("Status_PendingRestart"),
            DownloadStatus.Completed => Localizer.Get("Status_Completed"),
            DownloadStatus.Cancelling => Localizer.Get("Status_Cancelling"),
            DownloadStatus.Failed => Localizer.Get("Status_Failed"),
            DownloadStatus.Cancelled => Localizer.Get("Status_Cancelled"),
            _ => Localizer.Get("Status_Unknown"),
        };

    // Stores the full details text (e.g., "45% • 500 MB / 1.2 GB") for display.
    // Updated by DownloadItemJobReporter; survives page navigation.
    private string _displayDetailsText = string.Empty;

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

    public DownloadRecord ToRecord() => new()
    {
        LastAccessedAt = LastAccessedAt,
        StoreVersion = StoreVersion,
        ProductId = ProductId,
        RevisionId = RevisionId,
        Title = Title,
        LogoUrl = LogoUrl,
        PublisherName = PublisherName,
        Status = Status,
        DownloadedFiles = DownloadedFiles.Select(file => new DownloadedFile { Path = file.Path, Hash = file.Hash, IsMainPackage = file.IsMainPackage }).ToList(),
        InstallerType = InstallerType,
        WasDownloadOnly = WasDownloadOnly,
        IgnoreDependencyFilter = IgnoreDependencyFilter,
        InstallDependenciesSeparately = InstallDependenciesSeparately,
        PackageFamilyName = PackageFamilyName,
        DownloadPath = DownloadPath,
        PersistedError = PersistedError,
    };

    public static DownloadItem FromRecord(DownloadRecord record, ILocalizer localizer) => new(localizer)
    {
        LastAccessedAt = record.LastAccessedAt,
        StoreVersion = record.StoreVersion,
        ProductId = record.ProductId,
        RevisionId = record.RevisionId,
        Title = record.Title,
        LogoUrl = record.LogoUrl,
        PublisherName = record.PublisherName,
        Status = record.Status,
        DownloadedFiles = record.DownloadedFiles.Select(file => new DownloadedFile { Path = file.Path, Hash = file.Hash, IsMainPackage = file.IsMainPackage }).ToList(),
        InstallerType = record.InstallerType,
        WasDownloadOnly = record.WasDownloadOnly,
        IgnoreDependencyFilter = record.IgnoreDependencyFilter,
        InstallDependenciesSeparately = record.InstallDependenciesSeparately,
        PackageFamilyName = record.PackageFamilyName,
        DownloadPath = record.DownloadPath,
        PersistedError = record.PersistedError,
    };
}
