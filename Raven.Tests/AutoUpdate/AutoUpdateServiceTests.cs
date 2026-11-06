using System.Text;
using Raven.Core.AutoUpdate;
using Raven.Tests.Settings;

namespace Raven.Tests.AutoUpdate;

public sealed class AutoUpdateServiceTests
{
    private const string Exe = @"C:\Apps\Raven\Raven.exe";

    // Legacy-name cleanup has its own ownership regressions; these tests track the active task.
    private static string[] Commands(FakeSchtasks fake) =>
        [.. fake.Calls.Where(call => call[2] != @"\Raven\AutoUpdate").Select(call => call[0])];

    [Fact]
    public async Task Initialize_LoadsTheSavedPreferences()
    {
        var settings = new MemorySettingsStore();
        settings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings { Enabled = true, Interval = AutoUpdateInterval.Weekly };
        var service = new FakeSchtasks().CreateService(settings);

        await service.InitializeAsync();

        Assert.True(service.Current.Enabled);
        Assert.Equal(AutoUpdateInterval.Weekly, service.Current.Interval);
    }

    [Fact]
    public async Task Enabling_RegistersThenSaves()
    {
        var fake = new FakeSchtasks();
        var settings = new MemorySettingsStore();
        var service = fake.CreateService(settings);

        await service.UpdateAsync(s => s with { Enabled = true });

        Assert.Equal(["/Create"], Commands(fake));
        Assert.True((await settings.GetAsync(RavenSettings.AutoUpdate)).Enabled);
        Assert.Equal(Exe, await settings.GetAsync(RavenSettings.AutoUpdateTaskExecutable));
        Assert.True(service.Current.Enabled);
    }

    [Fact]
    public async Task Enabling_WhenRegistrationFails_SavesNothing()
    {
        var fake = new FakeSchtasks { ExitCodes = { ["/Create"] = 1 } };
        var settings = new MemorySettingsStore();
        var service = fake.CreateService(settings);

        await Assert.ThrowsAsync<AutoUpdateScheduleException>(() => service.UpdateAsync(s => s with { Enabled = true }));

        Assert.False(service.Current.Enabled);
        Assert.Empty(settings.Values);
    }

    [Fact]
    public async Task ChangingTheInterval_ReRegisters()
    {
        var fake = new FakeSchtasks();
        var service = fake.CreateService(new MemorySettingsStore());
        await service.UpdateAsync(s => s with { Enabled = true, Interval = AutoUpdateInterval.Daily });

        await service.UpdateAsync(s => s with { Interval = AutoUpdateInterval.Weekly });

        Assert.Equal(["/Create", "/Create"], Commands(fake));
        Assert.Contains("P7D", Encoding.Unicode.GetString(fake.LastXmlBytes!));
    }

    [Fact]
    public async Task ChangingAnotherPreference_WhileEnabled_LeavesTheTaskAlone()
    {
        var fake = new FakeSchtasks();
        var service = fake.CreateService(new MemorySettingsStore());
        await service.UpdateAsync(s => s with { Enabled = true });

        await service.UpdateAsync(s => s with { SkipOnMeteredConnection = false });

        Assert.Equal(["/Create"], Commands(fake));
        Assert.False(service.Current.SkipOnMeteredConnection);
    }

    [Fact]
    public async Task Disabling_SavesAndDeletesTheTask_EvenWhenDeletionFails()
    {
        var fake = new FakeSchtasks();
        var settings = new MemorySettingsStore();
        var service = fake.CreateService(settings);
        await service.UpdateAsync(s => s with { Enabled = true });
        fake.ExitCodes["/Delete"] = 1;

        await service.UpdateAsync(s => s with { Enabled = false });

        Assert.False((await settings.GetAsync(RavenSettings.AutoUpdate)).Enabled);
        Assert.False(service.Current.Enabled);
        Assert.Equal("/Delete", Commands(fake)[^1]);
    }

    [Fact]
    public async Task ExclusionChange_LeavesTheTaskAlone()
    {
        var fake = new FakeSchtasks();
        var settings = new MemorySettingsStore();
        var service = fake.CreateService(settings);
        await service.UpdateAsync(s => s with { Enabled = true });
        var calls = fake.Calls.Count;

        await service.SetExcludedAsync("A_x", true);
        Assert.Equal(["A_x"], (await settings.GetAsync(RavenSettings.AutoUpdate)).ExcludedPackageFamilies);

        await service.SetExcludedAsync("a_X", true);
        Assert.Equal(["A_x"], (await settings.GetAsync(RavenSettings.AutoUpdate)).ExcludedPackageFamilies);

        await service.SetExcludedAsync("A_X", false);
        Assert.Empty((await settings.GetAsync(RavenSettings.AutoUpdate)).ExcludedPackageFamilies);

        Assert.Equal(calls, fake.Calls.Count);
    }

    [Fact]
    public async Task ExclusionChange_InSelectedOnlyMode_UpdatesTheSelectionWithoutEnablingOtherApps()
    {
        var fake = new FakeSchtasks();
        var settings = new MemorySettingsStore();
        settings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings
        {
            Enabled = true,
            IncludedPackageFamilies = ["A_x"],
            ExcludedPackageFamilies = ["obsolete_x"],
        };
        var service = fake.CreateService(settings);
        await service.InitializeAsync();

        await service.SetExcludedAsync("B_x", false);
        Assert.Equal(["A_x", "B_x"], service.Current.IncludedPackageFamilies);
        Assert.Empty(service.Current.ExcludedPackageFamilies);

        await service.SetExcludedAsync("a_X", true);
        Assert.Equal(["B_x"], service.Current.IncludedPackageFamilies);
        Assert.True(service.Current.IsExcluded("A_x"));
        Assert.False(service.Current.IsExcluded("b_X"));
        Assert.True(service.Current.IsExcluded("New_x"));

        await service.SetExcludedAsync("B_X", true);
        Assert.Empty(service.Current.IncludedPackageFamilies!);
        Assert.True((await settings.GetAsync(RavenSettings.AutoUpdate)).Enabled);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task ResetToDefault_RestoresTheDefaults_AndDeletesTheTask()
    {
        var fake = new FakeSchtasks();
        var settings = new MemorySettingsStore();
        var service = fake.CreateService(settings);
        await service.UpdateAsync(s => s with { Enabled = true, Interval = AutoUpdateInterval.Weekly, ExcludedPackageFamilies = ["A_x"] });

        await service.ResetToDefaultAsync();

        var saved = await settings.GetAsync(RavenSettings.AutoUpdate);
        Assert.False(saved.Enabled);
        Assert.Equal(AutoUpdateInterval.Daily, saved.Interval);
        Assert.Empty(saved.ExcludedPackageFamilies);
        Assert.Equal("/Delete", Commands(fake)[^1]);
    }

    [Fact]
    public async Task UpdateAsync_ConcurrentChanges_AreAllSaved()
    {
        var settings = new MemorySettingsStore();
        var service = new FakeSchtasks().CreateService(settings);

        // Enabling goes first: it waits on schtasks while the exclusions arrive.
        await Task.WhenAll(
            service.UpdateAsync(s => s with { Enabled = true }),
            service.SetExcludedAsync("A_x", true),
            service.SetExcludedAsync("B_x", true));

        var saved = await settings.GetAsync(RavenSettings.AutoUpdate);
        Assert.True(saved.Enabled);
        Assert.Contains("A_x", saved.ExcludedPackageFamilies);
        Assert.Contains("B_x", saved.ExcludedPackageFamilies);
    }

    [Fact]
    public async Task EnsureScheduled_WhenDisabled_ChecksForOwnedStrayTasksWithoutCreatingAny()
    {
        var fake = new FakeSchtasks();
        var service = fake.CreateService(new MemorySettingsStore());

        await service.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.All(fake.Calls, call => Assert.Equal("/Query", call[0]));
        Assert.Empty(fake.Tasks);
    }

    [Fact]
    public async Task EnsureScheduled_WhenRegisteredForThisExe_OnlyQueries()
    {
        var fake = new FakeSchtasks();
        fake.Tasks[fake.CreateScheduler().TaskName] = AutoUpdateScheduler.BuildTaskXml(Exe, AutoUpdateInterval.Daily, FakeSchtasks.UserSid);
        var settings = SavedAsEnabled(Exe);
        var service = fake.CreateService(settings);
        await service.InitializeAsync();

        await service.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["/Query"], Commands(fake));
    }

    [Fact]
    public async Task EnsureScheduled_WhenExecutableMoved_ReRegisters()
    {
        var fake = new FakeSchtasks();
        var settings = SavedAsEnabled(@"D:\Old\Raven.exe");
        var service = fake.CreateService(settings);
        await service.InitializeAsync();

        await service.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.Contains("/Create", Commands(fake));
        Assert.Equal(Exe, await settings.GetAsync(RavenSettings.AutoUpdateTaskExecutable));
    }

    [Fact]
    public async Task EnsureScheduled_WhenTaskMissing_ReRegisters()
    {
        var fake = new FakeSchtasks { ExitCodes = { ["/Query"] = 1 } };
        var settings = SavedAsEnabled(Exe);
        var service = fake.CreateService(settings);
        await service.InitializeAsync();

        await service.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["/Query", "/Create"], Commands(fake));
    }

    [Fact]
    public async Task Initialize_LegacySixHours_ProjectsDailyAndPreservesOtherPreferences()
    {
        var settings = SavedAsLegacySixHours();
        var service = new FakeSchtasks().CreateService(settings);

        await service.InitializeAsync();

        Assert.Equal(AutoUpdateInterval.Daily, service.Current.Interval);
        Assert.True(service.Current.Enabled);
        Assert.False(service.Current.SkipOnMeteredConnection);
        Assert.False(service.Current.SkipOnBatterySaver);
        Assert.Equal(["A_x"], service.Current.IncludedPackageFamilies);
        Assert.Equal(["legacy_x"], service.Current.ExcludedPackageFamilies);
        Assert.Equal(AutoUpdateInterval.SixHours, (await settings.GetAsync(RavenSettings.AutoUpdate)).Interval);
    }

    [Fact]
    public async Task EnsureScheduled_LegacySixHours_ReplacesTheExistingScheduleBeforeSavingDaily()
    {
        var fake = new FakeSchtasks();
        var settings = SavedAsLegacySixHours();
        var service = fake.CreateService(settings);
        await service.InitializeAsync();

        await service.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["/Create"], Commands(fake));
        Assert.Contains("P1D", Encoding.Unicode.GetString(fake.LastXmlBytes!));
        var saved = await settings.GetAsync(RavenSettings.AutoUpdate);
        Assert.Equal(AutoUpdateInterval.Daily, saved.Interval);
        Assert.Equal(["A_x"], saved.IncludedPackageFamilies);
        Assert.False(saved.SkipOnBatterySaver);

        await service.EnsureScheduledAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["/Create", "/Query"], Commands(fake));
    }

    [Fact]
    public async Task LegacyMigration_WhenRegistrationFails_RemainsRetryableAfterRestart()
    {
        var fake = new FakeSchtasks { ExitCodes = { ["/Create"] = 1 } };
        var settings = SavedAsLegacySixHours();
        var service = fake.CreateService(settings);
        await service.InitializeAsync();

        await Assert.ThrowsAsync<AutoUpdateScheduleException>(() =>
            service.EnsureScheduledAsync(TestContext.Current.CancellationToken));

        Assert.Equal(AutoUpdateInterval.SixHours, (await settings.GetAsync(RavenSettings.AutoUpdate)).Interval);
        fake.ExitCodes["/Create"] = 0;
        var restarted = fake.CreateService(settings);
        await restarted.InitializeAsync();
        await restarted.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["/Create", "/Create"], Commands(fake));
        Assert.Equal(AutoUpdateInterval.Daily, (await settings.GetAsync(RavenSettings.AutoUpdate)).Interval);
    }

    [Fact]
    public async Task LegacyMigration_AnUnrelatedChangeMustRefreshTheTaskBeforeSaving()
    {
        var fake = new FakeSchtasks { ExitCodes = { ["/Create"] = 1 } };
        var settings = SavedAsLegacySixHours();
        var service = fake.CreateService(settings);
        await service.InitializeAsync();

        await Assert.ThrowsAsync<AutoUpdateScheduleException>(() =>
            service.UpdateAsync(preferences => preferences with { SkipOnMeteredConnection = true }));

        var unchanged = await settings.GetAsync(RavenSettings.AutoUpdate);
        Assert.Equal(AutoUpdateInterval.SixHours, unchanged.Interval);
        Assert.False(unchanged.SkipOnMeteredConnection);
        fake.ExitCodes["/Create"] = 0;
        await service.UpdateAsync(preferences => preferences with { SkipOnMeteredConnection = true });

        var saved = await settings.GetAsync(RavenSettings.AutoUpdate);
        Assert.Equal(AutoUpdateInterval.Daily, saved.Interval);
        Assert.True(saved.SkipOnMeteredConnection);
        Assert.Equal(["A_x"], saved.IncludedPackageFamilies);
        Assert.Equal(["/Create", "/Create"], Commands(fake));
    }

    [Fact]
    public async Task LegacyMigration_WhenDisabled_WaitsUntilTheNextSaveWithoutCreatingATask()
    {
        var fake = new FakeSchtasks();
        var settings = SavedAsLegacySixHours();
        var saved = await settings.GetAsync(RavenSettings.AutoUpdate);
        settings.Values[RavenSettings.AutoUpdate.Key] = saved with { Enabled = false };
        var service = fake.CreateService(settings);
        await service.InitializeAsync();

        await service.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AutoUpdateInterval.SixHours, (await settings.GetAsync(RavenSettings.AutoUpdate)).Interval);
        Assert.All(fake.Calls, call => Assert.Equal("/Query", call[0]));
        var callsBeforeSave = fake.Calls.Count;
        await service.UpdateAsync(preferences => preferences with { SkipOnMeteredConnection = true });
        Assert.Equal(AutoUpdateInterval.Daily, (await settings.GetAsync(RavenSettings.AutoUpdate)).Interval);
        Assert.Equal(callsBeforeSave, fake.Calls.Count);
        await service.UpdateAsync(preferences => preferences with { Enabled = true });
        Assert.Equal(["/Query", "/Create"], Commands(fake));
        Assert.Contains("P1D", Encoding.Unicode.GetString(fake.LastXmlBytes!));
    }

    private static MemorySettingsStore SavedAsLegacySixHours()
    {
        var settings = SavedAsEnabled(Exe);
        settings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings
        {
            Enabled = true,
            Interval = AutoUpdateInterval.SixHours,
            SkipOnMeteredConnection = false,
            SkipOnBatterySaver = false,
            IncludedPackageFamilies = ["A_x"],
            ExcludedPackageFamilies = ["legacy_x"],
        };
        return settings;
    }

    private static MemorySettingsStore SavedAsEnabled(string registeredExe)
    {
        var settings = new MemorySettingsStore();
        settings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings { Enabled = true };
        settings.Values[RavenSettings.AutoUpdateTaskExecutable.Key] = registeredExe;
        return settings;
    }
}
