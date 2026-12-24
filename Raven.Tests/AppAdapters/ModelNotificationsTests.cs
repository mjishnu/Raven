using Raven.Models;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public class ModelNotificationsTests
{
    [Theory]
    [InlineData(null, "N/A")]
    [InlineData("", "N/A")]
    [InlineData("  ", "N/A")]
    [InlineData("1.2.3.4", "1.2.3.4")]
    public void MissingVersion_UsesTheExistingFallback(string? value, string expected)
    {
        var model = new AppInfo { Version = value };
        Assert.Equal(expected, model.Version);
    }

    [Fact]
    public void UpdateStatus_NotifiesItsDerivedState_AndProgressIsThrottled()
    {
        var model = new UpdateItem(TestLocalizer.Instance);
        var names = new List<string?>();
        model.PropertyChanged += (_, args) => names.Add(args.PropertyName);
        model.Status = DownloadStatus.Downloading;
        Assert.Contains(nameof(UpdateItem.IsProgressVisible), names);
        Assert.Contains(nameof(UpdateItem.IsVersionVisible), names);
        Assert.Contains(nameof(UpdateItem.IsCheckboxEnabled), names);
        names.Clear();
        model.Progress = 10.1;
        model.Progress = 10.9;
        Assert.Equal(1, names.Count(name => name == nameof(UpdateItem.Progress)));
        Assert.Equal(10.9, model.Progress);
    }

    [Fact]
    public void AppInfo_UsesTheQuickLogoUntilTheFullLogoArrives()
    {
        var model = new AppInfo();
        model.SetQuickLogo("quick");
        Assert.Equal("quick", model.LogoUrl);
        var changed = false;
        model.PropertyChanged += (_, args) => changed |= args.PropertyName == nameof(AppInfo.LogoUrl);
        model.Logo = new Image("full", "Transparent", 0, 0);
        Assert.True(changed);
        Assert.Equal("full", model.LogoUrl);
        Assert.Equal("N/A", model.LastUpdated);
    }
}
