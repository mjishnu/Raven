namespace Raven.Tests.Settings;

public sealed class NotificationSettingsServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "raven-notification-settings-" + Guid.NewGuid().ToString("N"));

    private string SettingsFile => Path.Combine(_root, "LocalSettings.json");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    [Fact]
    public async Task Choice_IsReadByAnotherProcessWithReadOnlySettings()
    {
        await new NotificationSettingsService(new SettingsStore(SettingsFile)).UpdateAsync(s => s with { AutomaticUpdates = false });

        var headless = new NotificationSettingsService(new SettingsStore(SettingsFile, readOnly: true));
        await headless.InitializeAsync();

        Assert.Equal(new NotificationSettings { AppInstalls = true, AutomaticUpdates = false }, headless.Current);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"Notifications":"{}"}""")]
    public async Task MissingValues_AreOn(string json)
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(SettingsFile, json, TestContext.Current.CancellationToken);
        var service = new NotificationSettingsService(new SettingsStore(SettingsFile));

        await service.InitializeAsync();

        Assert.Equal(new NotificationSettings(), service.Current);
        Assert.True(service.Current is { AppInstalls: true, AutomaticUpdates: true });
    }
}
