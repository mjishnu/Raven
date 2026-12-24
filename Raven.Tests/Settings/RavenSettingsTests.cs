using System.Text.Json;
using Raven.Core.AutoUpdate;
using Raven.Core.Persistence;

namespace Raven.Tests.Settings;

public sealed class RavenSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "raven-tests-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_dir, "LocalSettings.json");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    // LocalSettings.json as the current release writes it (each value is itself JSON), including keys
    // from older versions that this version no longer reads.
    private const string TodaysLocalSettingsJson = """
        {"PreferredArchitectureRid":"\u0022x64\u0022","CheckForAppUpdatesOnStartup":"true","AppBackgroundRequestedTheme":"\u0022Dark\u0022","AppMarket":"\u0022IN\u0022","AppLanguage":"\u0022en\u0022","LastAppUpdateCheckUtc":"\u00222026-10-17T18:09:01.1873568\u002B00:00\u0022","CustomDownloadFolder":"\u0022C:\\\\Users\\\\u\\\\AppData\\\\Local\\\\Raven\\\\Downloads\u0022","SavedProxies":"[]","ActiveProxyId":"null"}
        """;

    private async Task WriteFileAsync(string json)
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(FilePath, json, TestContext.Current.CancellationToken);
    }

    private async Task<Dictionary<string, string>> ReadRawAsync() =>
        JsonSerializer.Deserialize(
            await File.ReadAllTextAsync(FilePath, TestContext.Current.CancellationToken),
            CoreJsonContext.Default.DictionaryStringString)!;

    [Fact]
    public async Task TodaysLocalSettingsJson_Loads()
    {
        await WriteFileAsync(TodaysLocalSettingsJson);
        var store = new SettingsStore(FilePath);

        Assert.Equal("x64", await store.GetAsync(RavenSettings.PreferredArchitecture));
        Assert.True(await store.GetAsync(RavenSettings.CheckForAppUpdatesOnStartup));
        Assert.Equal("Dark", await store.GetAsync(RavenSettings.Theme));
        Assert.Equal("IN", await store.GetAsync(RavenSettings.Market));
        Assert.Equal("en", await store.GetAsync(RavenSettings.Language));
        Assert.Equal(
            new DateTimeOffset(2026, 10, 17, 18, 9, 1, TimeSpan.Zero).AddTicks(1873568),
            await store.GetAsync(RavenSettings.LastAppUpdateCheck));
    }

    [Fact]
    public async Task ChangingOneSetting_KeepsEveryOtherKeyAndValue()
    {
        await WriteFileAsync(TodaysLocalSettingsJson);
        var before = await ReadRawAsync();

        await new SettingsStore(FilePath).SetAsync(RavenSettings.Theme, "Light");

        var after = await ReadRawAsync();
        Assert.Equal("\"Light\"", after[RavenSettings.Theme.Key]);
        before[RavenSettings.Theme.Key] = "\"Light\"";
        Assert.Equal(before.OrderBy(p => p.Key), after.OrderBy(p => p.Key));
    }

    [Fact]
    public async Task AValueOfTheWrongShape_FallsBackToItsDefault()
    {
        await WriteFileAsync("""
            {"CheckForAppUpdatesOnStartup":"\u0022yes\u0022","LastAppUpdateCheckUtc":"42","AppMarket":"{","AppLanguage":"null"}
            """);
        var store = new SettingsStore(FilePath);

        Assert.True(await store.GetAsync(RavenSettings.CheckForAppUpdatesOnStartup));
        Assert.Null(await store.GetAsync(RavenSettings.LastAppUpdateCheck));
        Assert.Null(await store.GetAsync(RavenSettings.Market));
        Assert.Null(await store.GetAsync(RavenSettings.Language));
    }

    [Fact]
    public async Task AutoUpdate_DefaultsToOffDailyWithBothGuards()
    {
        var settings = await new SettingsStore(FilePath).GetAsync(RavenSettings.AutoUpdate);

        Assert.False(settings.Enabled);
        Assert.Equal(AutoUpdateInterval.Daily, settings.Interval);
        Assert.True(settings.SkipOnMeteredConnection);
        Assert.True(settings.SkipOnBatterySaver);
        Assert.Empty(settings.ExcludedPackageFamilies);
    }

    [Fact]
    public async Task AutoUpdate_RoundTripsThroughTheSettingsFile()
    {
        await new SettingsStore(FilePath).SetAsync(RavenSettings.AutoUpdate, new AutoUpdateSettings
        {
            Enabled = true,
            Interval = AutoUpdateInterval.Weekly,
            SkipOnMeteredConnection = false,
            ExcludedPackageFamilies = ["Contoso.App_8wekyb3d8bbwe"],
        });

        var settings = await new SettingsStore(FilePath).GetAsync(RavenSettings.AutoUpdate);

        Assert.True(settings.Enabled);
        Assert.Equal(AutoUpdateInterval.Weekly, settings.Interval);
        Assert.False(settings.SkipOnMeteredConnection);
        Assert.True(settings.SkipOnBatterySaver);
        Assert.Equal("Contoso.App_8wekyb3d8bbwe", Assert.Single(settings.ExcludedPackageFamilies));
        Assert.Contains("\"Interval\":\"Weekly\"", (await ReadRawAsync())["AutoUpdate"]);
    }

    [Fact]
    public async Task AutoUpdate_Monthly_RoundTripsAsANamedInterval()
    {
        await new SettingsStore(FilePath).SetAsync(RavenSettings.AutoUpdate, new AutoUpdateSettings
        {
            Enabled = true,
            Interval = AutoUpdateInterval.Monthly,
            IncludedPackageFamilies = ["Contoso_family"],
        });

        var settings = await new SettingsStore(FilePath).GetAsync(RavenSettings.AutoUpdate);

        Assert.Equal(AutoUpdateInterval.Monthly, settings.Interval);
        Assert.Equal(["Contoso_family"], settings.IncludedPackageFamilies);
        Assert.Contains("Monthly", (await ReadRawAsync())["AutoUpdate"]);
    }

    [Fact]
    public async Task AutoUpdate_MissingFields_UseDefaults()
    {
        await WriteFileAsync("""
            {"AutoUpdate":"{\u0022Enabled\u0022:true}"}
            """);

        var settings = await new SettingsStore(FilePath).GetAsync(RavenSettings.AutoUpdate);

        Assert.True(settings.Enabled);
        Assert.Equal(AutoUpdateInterval.Daily, settings.Interval);
        Assert.True(settings.SkipOnMeteredConnection);
        Assert.True(settings.SkipOnBatterySaver);
        Assert.Empty(settings.ExcludedPackageFamilies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutoUpdate_SelectedFamilies_RoundTripThroughTheSettingsFile(bool selectAnApp)
    {
        string[] included = selectAnApp ? ["Contoso.App_8wekyb3d8bbwe"] : [];
        await new SettingsStore(FilePath).SetAsync(RavenSettings.AutoUpdate, new AutoUpdateSettings
        {
            Enabled = true,
            IncludedPackageFamilies = included,
        });

        var settings = await new SettingsStore(FilePath).GetAsync(RavenSettings.AutoUpdate);

        Assert.NotNull(settings.IncludedPackageFamilies);
        Assert.Equal(included, settings.IncludedPackageFamilies);
        Assert.Equal(!selectAnApp, settings.IsExcluded("contoso.app_8WEKYB3D8BBWE"));
        Assert.True(settings.IsExcluded("Other_x"));
    }

    [Fact]
    public async Task AutoUpdate_LegacyJsonWithoutSelections_KeepsOptOutBehavior()
    {
        await WriteFileAsync("""
            {"AutoUpdate":"{\u0022Enabled\u0022:true,\u0022ExcludedPackageFamilies\u0022:[\u0022Contoso.App_8wekyb3d8bbwe\u0022]}"}
            """);

        var settings = await new SettingsStore(FilePath).GetAsync(RavenSettings.AutoUpdate);

        Assert.Null(settings.IncludedPackageFamilies);
        Assert.True(settings.IsExcluded("contoso.app_8WEKYB3D8BBWE"));
        Assert.False(settings.IsExcluded("Other_x"));
    }

    [Fact]
    public void AutoUpdate_WithAppIncluded_UpdatesSelectedFamiliesWithoutMutatingOtherPreferences()
    {
        var original = new AutoUpdateSettings
        {
            Enabled = true,
            Interval = AutoUpdateInterval.Weekly,
            SkipOnMeteredConnection = false,
            SkipOnBatterySaver = false,
            IncludedPackageFamilies = ["Alpha_x", "ALPHA_X"],
            ExcludedPackageFamilies = ["ALPHA_X", "obsolete_x"],
        };
        Assert.False(original.IsExcluded("alpha_x"));

        var selected = original.WithAppIncluded("beta_x", true).WithAppIncluded("BETA_X", true);
        var removed = selected.WithAppIncluded("aLpHa_X", false);

        Assert.Equal(["Alpha_x", "beta_x"], selected.IncludedPackageFamilies);
        Assert.Equal(["beta_x"], removed.IncludedPackageFamilies);
        Assert.Empty(removed.ExcludedPackageFamilies);
        Assert.True(removed.Enabled);
        Assert.Equal(AutoUpdateInterval.Weekly, removed.Interval);
        Assert.False(removed.SkipOnMeteredConnection);
        Assert.False(removed.SkipOnBatterySaver);
        Assert.True(removed.IsExcluded("Alpha_x"));
        Assert.False(removed.IsExcluded("BETA_X"));
        Assert.True(removed.IsExcluded("New_x"));
        Assert.Equal(["Alpha_x", "ALPHA_X"], original.IncludedPackageFamilies);
        Assert.Equal(["ALPHA_X", "obsolete_x"], original.ExcludedPackageFamilies);

        var empty = removed.WithAppIncluded("BETA_X", false);
        Assert.NotNull(empty.IncludedPackageFamilies);
        Assert.Empty(empty.IncludedPackageFamilies);
        Assert.True(empty.IsExcluded("beta_x"));
        Assert.True(empty.IsExcluded("New_x"));
    }

    [Fact]
    public void AutoUpdate_WithAppIncluded_UpdatesLegacyExclusionsCaseInsensitively()
    {
        var settings = new AutoUpdateSettings { ExcludedPackageFamilies = ["Alpha_x", "ALPHA_X"] };

        var included = settings.WithAppIncluded("aLpHa_X", true);
        var excluded = included.WithAppIncluded("beta_x", false).WithAppIncluded("BETA_X", false);

        Assert.Null(excluded.IncludedPackageFamilies);
        Assert.Empty(included.ExcludedPackageFamilies);
        Assert.Equal(["beta_x"], excluded.ExcludedPackageFamilies);
        Assert.False(excluded.IsExcluded("Alpha_x"));
        Assert.True(excluded.IsExcluded("BETA_X"));
        Assert.False(excluded.IsExcluded("New_x"));
    }

    [Fact]
    public async Task AutoUpdate_SelectedFamiliesFromTheSettingsFile_ExcludeOtherAndNewApps()
    {
        await WriteFileAsync("""
            {"AutoUpdate":"{\u0022Enabled\u0022:true,\u0022IncludedPackageFamilies\u0022:[\u0022Contoso.App_8wekyb3d8bbwe\u0022]}"}
            """);

        var settings = await new SettingsStore(FilePath).GetAsync(RavenSettings.AutoUpdate);

        Assert.False(settings.IsExcluded("contoso.app_8WEKYB3D8BBWE"));
        Assert.True(settings.IsExcluded("Other_x"));
        Assert.True(settings.IsExcluded("NewlyInstalled_x"));
    }

    [Fact]
    public async Task AutoUpdate_UnreadableValue_ReadsAsDisabledDefaults()
    {
        await WriteFileAsync("""
            {"AutoUpdate":"{\u0022Enabled\u0022:true,\u0022Interval\u0022:\u0022Hourly\u0022}"}
            """);

        var settings = await new SettingsStore(FilePath).GetAsync(RavenSettings.AutoUpdate);

        Assert.False(settings.Enabled);
    }

    [Fact]
    public void AutoUpdateSettings_IsExcluded_IgnoresCase()
    {
        var settings = new AutoUpdateSettings { ExcludedPackageFamilies = ["Contoso.App_8wekyb3d8bbwe"] };

        Assert.True(settings.IsExcluded("contoso.app_8WEKYB3D8BBWE"));
        Assert.False(settings.IsExcluded("Other_x"));
    }
}
