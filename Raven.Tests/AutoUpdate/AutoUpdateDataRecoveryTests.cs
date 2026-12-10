using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.AutoUpdate;
using Raven.Core.Jobs;
using Raven.Core.Packages;
using Raven.Core.Persistence;
using Raven.Services;
using Raven.Tests.AppAdapters;
using Raven.Tests.Settings;
using Raven.ViewModels;

namespace Raven.Tests.AutoUpdate;

public sealed class AutoUpdateDataRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "raven-auto-update-data-" + Guid.NewGuid().ToString("N"));
    private readonly RavenPaths _paths;

    public AutoUpdateDataRecoveryTests()
    {
        _paths = new RavenPaths(_root, Path.Combine(_root, "Temp"));
        Directory.CreateDirectory(_paths.ApplicationDataDirectory);
    }

    [Fact]
    public async Task SettingsWithNullExclusions_PreserveEnabledLegacySelection()
    {
        var settings = await SettingsAsync("""
            {"Enabled":true,"ExcludedPackageFamilies":null,"IncludedPackageFamilies":null}
            """);

        var preferences = await settings.GetAsync(RavenSettings.AutoUpdate);

        Assert.True(preferences.Enabled);
        Assert.Null(preferences.IncludedPackageFamilies);
        Assert.False(preferences.IsExcluded("Contoso_family"));
        var excluded = preferences.WithAppIncluded("Contoso_family", false);
        Assert.True(excluded.IsExcluded("CONTOSO_FAMILY"));
        Assert.False(excluded.IsExcluded("Other_family"));
        await settings.SetAsync(RavenSettings.AutoUpdate, excluded);
        var reopened = await new SettingsStore(_paths.LocalSettingsFile).GetAsync(RavenSettings.AutoUpdate);
        Assert.True(reopened.Enabled);
        Assert.Null(reopened.IncludedPackageFamilies);
        Assert.True(reopened.IsExcluded("Contoso_family"));
        Assert.False(File.Exists(_paths.LocalSettingsFile + ".corrupted"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"Updated\":null,\"Failed\":null")]
    public async Task HistoryWithMissingOrNullCollections_CanBePresented(string collections)
    {
        await File.WriteAllTextAsync(_paths.AutoUpdateHistoryFile,
            "[{\"FinishedAt\":\"2026-11-01T12:00:00Z\",\"Outcome\":\"Completed\"" + collections + "}]",
            TestContext.Current.CancellationToken);

        var run = Assert.Single(await History().LoadAsync());

        Assert.Equal("AutoUpdate_ResultUpToDate", AutoUpdateText.Result(run, TestLocalizer.Instance));
        Assert.Empty(AutoUpdateText.DetailLines(run, TestLocalizer.Instance));
        Assert.Null(AutoUpdateText.Notification(run, TestLocalizer.Instance));
        Assert.Empty(run.Updated);
        Assert.Empty(run.UpdatedProductIds);
        Assert.Empty(run.Failed);
    }

    [Fact]
    public async Task SkippedRun_WithNullHistoryRow_AppendsAndPreservesValidHistory()
    {
        const string historyJson = """
            [null,{"FinishedAt":"2026-11-01T12:00:00Z","Outcome":"Completed","Updated":["Earlier app"],"Failed":[]}]
            """;
        await File.WriteAllTextAsync(_paths.AutoUpdateHistoryFile, historyJson, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(_paths.AutoUpdateHistoryFile + ".backup", "[]", TestContext.Current.CancellationToken);
        var settings = await SettingsAsync("""{"Enabled":true}""");
        var locale = new LocaleService(settings, new RecordingLanguageOverride());
        await locale.InitializeAsync();
        var runner = new AutoUpdateRunner(settings, locale, new MeteredConditions(),
            (_, _, _) => throw new InvalidOperationException("A metered skip must not check for updates."),
            new NoJobs(), new AutoUpdateHandoverStore(_paths, TimeProvider.System),
            () => History(), TimeProvider.System, NullLogger<AutoUpdateRunner>.Instance);

        var summary = await runner.RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AutoUpdateOutcome.SkippedMeteredConnection, summary!.Outcome);
        var runs = await History().LoadAsync();
        Assert.Equal(2, runs.Count);
        Assert.Equal(AutoUpdateOutcome.SkippedMeteredConnection, runs[0].Outcome);
        Assert.Equal(["Earlier app"], runs[1].Updated);
        Assert.Equal(historyJson, await File.ReadAllTextAsync(_paths.AutoUpdateHistoryFile + ".backup", TestContext.Current.CancellationToken));
        Assert.False(File.Exists(_paths.AutoUpdateHistoryFile + ".corrupted"));
    }

    [Fact]
    public async Task SettingsHistory_WithNullRowAndCollections_ShowsValidPeersWithoutRewriting()
    {
        const string historyJson = """
            [
              null,
              {"FinishedAt":"2026-11-02T12:00:00Z","Outcome":"Completed"},
              {"FinishedAt":"2026-11-01T12:00:00Z","Outcome":"Completed","Updated":["Earlier app"],"Failed":null}
            ]
            """;
        await File.WriteAllTextAsync(_paths.AutoUpdateHistoryFile, historyJson, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(_paths.AutoUpdateHistoryFile + ".backup", "[]", TestContext.Current.CancellationToken);
        var settings = await SettingsAsync("""{"Enabled":true}""");
        var service = new AutoUpdateService(settings, new FakeSchtasks().CreateScheduler(), NullLogger<AutoUpdateService>.Instance);
        await service.InitializeAsync();
        var model = new AutoUpdateSettingsViewModel(service, new EmptyInstalledPackages(), () => History(readOnly: true),
            TestLocalizer.Instance, NullLogger<AutoUpdateSettingsViewModel>.Instance);

        await model.LoadCommand.ExecuteAsync(null);

        Assert.True(model.IsEnabled);
        Assert.Equal(2, model.History.Count);
        Assert.Equal("AutoUpdate_ResultUpToDate", model.History[0].Result);
        Assert.Equal("AutoUpdate_ResultUpdated", model.History[1].Result);
        Assert.Equal("AutoUpdate_UpdatedApps", model.History[1].Details);
        Assert.Equal(historyJson, await File.ReadAllTextAsync(_paths.AutoUpdateHistoryFile, TestContext.Current.CancellationToken));
        Assert.Equal("[]", await File.ReadAllTextAsync(_paths.AutoUpdateHistoryFile + ".backup", TestContext.Current.CancellationToken));
        Assert.False(File.Exists(_paths.AutoUpdateHistoryFile + ".corrupted"));
    }

    private async Task<SettingsStore> SettingsAsync(string preferencesJson)
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, string> { [RavenSettings.AutoUpdate.Key] = preferencesJson });
        await File.WriteAllTextAsync(_paths.LocalSettingsFile, json, TestContext.Current.CancellationToken);
        return new SettingsStore(_paths.LocalSettingsFile);
    }

    private PersistentListStore<AutoUpdateRunSummary> History(bool readOnly = false) =>
        new(_paths.AutoUpdateHistoryFile, AutoUpdateRunSummary.JsonTypeInfo, readOnly);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class NoJobs : IAutoUpdateJobs
    {
        public Task<AutoUpdateJobResult> RunAsync(PackageJobRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A metered skip must not run package jobs.");

        public void Discard(string productId) =>
            throw new InvalidOperationException("A metered skip must not discard downloads.");
    }

    private sealed class MeteredConditions : IDeviceConditions
    {
        public bool IsOnMeteredConnection() => true;
        public bool IsBatterySaverOn() => false;
    }

    private sealed class EmptyInstalledPackages : IInstalledPackages
    {
        public Task<IReadOnlyList<InstalledPackage>> GetStoreAppsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<InstalledPackage>>([]);

        public Task<InstalledPackage?> FindAsync(string? packageFamilyName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
