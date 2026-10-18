using System.Text.Json;
using Raven.Core.Persistence;

namespace Raven.Core.Tests.Settings;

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
    public async Task ASetOfPackageFamilyNames_CanCompareCaseInsensitively()
    {
        var pfns = new Setting<HashSet<string>>(
            "TestPfns", [], CoreJsonContext.Default.HashSetString, s => new(s, StringComparer.OrdinalIgnoreCase));
        await new SettingsStore(FilePath).SetAsync(pfns, ["Contoso.App_8wekyb3d8bbwe"]);

        var read = await new SettingsStore(FilePath).GetAsync(pfns);

        Assert.Contains("CONTOSO.APP_8WEKYB3D8BBWE", read);
    }
}
