using CommunityToolkit.Mvvm.ComponentModel;
using System.Globalization;
using StoreListings.Library;

namespace Raven.Models;

public partial class AppInfo : ObservableObject
{
    public void SetValues(
        Image logo,
        List<Image> screenshots,
        string? lastUpdated,
        string? version,
        string title,
        string publisherName,
        string? description,
        double? rating,
        long? ratingCount,
        long? size
    )
    {
        Logo = logo;
        Screenshots = screenshots;
        SetVersionDetails(version, lastUpdated, size);
        Title = title;
        PublisherName = publisherName;
        Description = description;
        Rating = rating;
        RatingCount = FormatRatingCount(ratingCount);
    }

    public void SetVersionDetails(string? version, string? lastUpdated, long? size)
    {
        Version = version;
        LastUpdated = lastUpdated;
        Size = FormatSize(size);
    }

    public const string VersionUnavailable = "N/A";

    public string? Version
    {
        get => string.IsNullOrWhiteSpace(field) ? VersionUnavailable : field;
        set => SetProperty(ref field, value);
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(LogoUrl))]
    public partial Image? Logo { get; set; }

    [ObservableProperty]
    public partial List<Image> Screenshots { get; set; } = [];

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PublisherName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double? Rating { get; set; }

    [ObservableProperty]
    public partial string? RatingCount { get; set; }

    private string? _quickLogoUrl;
    public string? LogoUrl => !string.IsNullOrWhiteSpace(Logo?.Url) ? Logo.Url : _quickLogoUrl;
    public void SetQuickLogo(string? url)
    {
        if (_quickLogoUrl != url)
        {
            _quickLogoUrl = url;
            OnPropertyChanged(nameof(LogoUrl));
        }
    }

    public string? LastUpdated
    {
        get => !string.IsNullOrWhiteSpace(field) && DateTime.TryParse(field, out var parsed)
            ? parsed.ToString("MMMM dd, yyyy", CultureInfo.CurrentCulture) : "N/A";
        set => SetProperty(ref field, value);
    }

    public string? Description
    {
        get => field ?? "N/A";
        set => SetProperty(ref field, value);
    } = string.Empty;

    public string? Size
    {
        get => field ?? "N/A";
        set => SetProperty(ref field, value);
    } = string.Empty;

    private static string? FormatRatingCount(long? val)
    {
        if (val.HasValue)
        {
            var count = val.Value;
            if (count >= 1_000_000_000)
                return (count / 1_000_000_000D).ToString("0.#", CultureInfo.CurrentCulture) + "B";
            if (count >= 1_000_000)
                return (count / 1_000_000D).ToString("0.#", CultureInfo.CurrentCulture) + "M";
            if (count >= 1_000)
                return (count / 1_000D).ToString("0", CultureInfo.CurrentCulture) + "K";
            if (count > 0)
                return count.ToString(CultureInfo.CurrentCulture);
        }
        return null;
    }

    private static string? FormatSize(long? val)
    {
        if (val.HasValue)
        {
            var sizeInBytes = val.Value;
            const long KB = 1024L;
            const long MB = KB * 1024L;
            const long GB = MB * 1024L;
            const long TB = GB * 1024L;

            if (sizeInBytes >= TB)
                return (sizeInBytes / (double)TB).ToString("0.#", CultureInfo.CurrentCulture) + " TB";
            if (sizeInBytes >= GB)
                return (sizeInBytes / (double)GB).ToString("0.#", CultureInfo.CurrentCulture) + " GB";
            if (sizeInBytes >= MB)
                return (sizeInBytes / (double)MB).ToString("0.#", CultureInfo.CurrentCulture) + " MB";
            if (sizeInBytes >= KB)
                return (sizeInBytes / (double)KB).ToString("0.#", CultureInfo.CurrentCulture) + " KB";
            return sizeInBytes + " B";
        }
        return null;
    }
}
