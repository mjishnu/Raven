using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.AutoUpdate;
using Raven.Tests.Settings;

namespace Raven.Tests.AutoUpdate;

public sealed class AutoUpdateRecoveryTests
{
    [Fact]
    public async Task ResetWhileAlreadyDisabled_RemovesOwnedStrayAndLegacyTasks()
    {
        var fake = new FakeSchtasks();
        fake.Tasks[Name] = Definition(AutoUpdateInterval.Daily);
        fake.Tasks[LegacyName] = Definition(AutoUpdateInterval.Daily);
        var service = await ServiceAsync(new AutoUpdateSettings(), fake);

        await service.ResetToDefaultAsync();

        Assert.False(fake.Tasks.ContainsKey(Name));
        Assert.False(fake.Tasks.ContainsKey(LegacyName));
    }

    private const string Exe = @"C:\Apps\Raven\Raven.exe";
    private const string Name = @"\Raven AutoUpdate-S-1-5-21-1000";
    private const string LegacyName = @"\Raven\AutoUpdate";
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    [Fact]
    public async Task Reconcile_MigratesOwnedLegacyTask_WithoutRemovingCurrentTask()
    {
        var fake = new FakeSchtasks();
        fake.Tasks[LegacyName] = Definition(AutoUpdateInterval.TwelveHours);
        fake.Tasks[Name] = Definition(AutoUpdateInterval.Daily);
        var service = await ServiceAsync(Enabled(), fake);

        await service.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.False(fake.Tasks.ContainsKey(LegacyName));
        Assert.True(fake.Tasks.ContainsKey(Name));
        Assert.DoesNotContain(fake.Calls, call => call[0] == "/Create");
    }

    [Theory]
    [InlineData("UserId", "S-1-5-21-2000")]
    [InlineData("Command", @"C:\Other\Other.exe")]
    [InlineData("Arguments", "--something-else")]
    public async Task Reconcile_PreservesLegacyTaskWithDifferentOwnerOrAction(string element, string value)
    {
        var fake = new FakeSchtasks();
        var xml = XDocument.Parse(Definition(AutoUpdateInterval.Daily));
        xml.Descendants(Ns + element).Single().Value = value;
        fake.Tasks[LegacyName] = xml.ToString();
        var service = await ServiceAsync(Enabled(), fake);

        await service.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.True(fake.Tasks.ContainsKey(LegacyName));
        Assert.True(fake.Tasks.ContainsKey(Name));
    }

    [Fact]
    public async Task ChangingInterval_WhenPreferencesCannotBeSaved_RestoresPreviousSchedule()
    {
        var fake = new FakeSchtasks();
        fake.Tasks[Name] = Definition(AutoUpdateInterval.Daily);
        var settings = new FailingSettings(Enabled()) { FailPreferences = true };
        var service = await ServiceAsync(settings, fake);

        await Assert.ThrowsAsync<IOException>(() => service.UpdateAsync(s => s with { Interval = AutoUpdateInterval.Weekly }));

        Assert.Equal(AutoUpdateInterval.Daily, service.Current.Interval);
        Assert.Equal(AutoUpdateInterval.Daily, (await settings.GetAsync(RavenSettings.AutoUpdate)).Interval);
        Assert.Equal("P1D", Repetition(fake.Tasks[Name]));
    }

    [Fact]
    public async Task Enabling_WhenPreferencesCannotBeSaved_RemovesTheNewTask()
    {
        var fake = new FakeSchtasks();
        var settings = new FailingSettings(new()) { FailPreferences = true };
        var service = await ServiceAsync(settings, fake);

        await Assert.ThrowsAsync<IOException>(() => service.UpdateAsync(s => s with { Enabled = true }));

        Assert.False(service.Current.Enabled);
        Assert.False((await settings.GetAsync(RavenSettings.AutoUpdate)).Enabled);
        Assert.False(fake.Tasks.ContainsKey(Name));
    }

    [Fact]
    public async Task FailedCompensation_IsReconciledFromSavedPreferencesAfterRestart()
    {
        var fake = new FakeSchtasks();
        fake.Tasks[Name] = Definition(AutoUpdateInterval.Daily);
        fake.CreateExitCodes.Enqueue(0);
        fake.CreateExitCodes.Enqueue(1);
        var settings = new FailingSettings(Enabled()) { FailPreferences = true };
        var service = await ServiceAsync(settings, fake);

        await Assert.ThrowsAsync<IOException>(() => service.UpdateAsync(s => s with { Interval = AutoUpdateInterval.Weekly }));
        Assert.Equal("P7D", Repetition(fake.Tasks[Name]));
        settings.FailPreferences = false;
        var restarted = await ServiceAsync(settings, fake);

        await restarted.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.Equal("P1D", Repetition(fake.Tasks[Name]));
        Assert.Equal(AutoUpdateInterval.Daily, restarted.Current.Interval);
    }

    [Fact]
    public async Task DisabledAfterFailedEnableCompensation_RemovesStrayTaskOnRestart()
    {
        var fake = new FakeSchtasks { ExitCodes = { ["/Delete"] = 1 } };
        var settings = new FailingSettings(new()) { FailPreferences = true };
        var service = await ServiceAsync(settings, fake);
        await Assert.ThrowsAsync<IOException>(() => service.UpdateAsync(s => s with { Enabled = true }));
        Assert.True(fake.Tasks.ContainsKey(Name));
        fake.ExitCodes.Clear();
        var restarted = await ServiceAsync(settings, fake);

        await restarted.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.False(fake.Tasks.ContainsKey(Name));
        Assert.False(restarted.Current.Enabled);
    }

    [Theory]
    [InlineData("Interval", "PT12H")]
    [InlineData("Arguments", "--wrong")]
    [InlineData("RunLevel", "HighestAvailable")]
    [InlineData("Enabled", "false")]
    public async Task Reconcile_RepairsActualDefinitionEvenWhenRecordedExecutableMatches(string element, string value)
    {
        var fake = new FakeSchtasks();
        var xml = XDocument.Parse(Definition(AutoUpdateInterval.Daily));
        xml.Descendants(Ns + element).First().Value = value;
        fake.Tasks[Name] = xml.ToString();
        var service = await ServiceAsync(Enabled(), fake);

        await service.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.Equal("P1D", Repetition(fake.Tasks[Name]));
        var repaired = XDocument.Parse(fake.Tasks[Name]);
        Assert.Equal("--background-update", repaired.Descendants(Ns + "Arguments").Single().Value);
        Assert.Equal("LeastPrivilege", repaired.Descendants(Ns + "RunLevel").Single().Value);
        Assert.Equal("true", repaired.Descendants(Ns + "Enabled").First().Value);
    }

    [Fact]
    public async Task FailedPreferencesSave_AfterExecutableMoved_PreservesIdentityForLegacyCleanupAfterRestart()
    {
        const string oldExe = @"D:\Old\Raven.exe";
        var fake = new FakeSchtasks();
        fake.Tasks[LegacyName] = AutoUpdateScheduler.BuildTaskXml(oldExe, AutoUpdateInterval.Daily, FakeSchtasks.UserSid);
        var settings = new FailingSettings(Enabled()) { FailPreferences = true };
        await settings.SetAsync(RavenSettings.AutoUpdateTaskExecutable, oldExe);
        var service = await ServiceAsync(settings, fake);

        await Assert.ThrowsAsync<IOException>(() => service.UpdateAsync(s => s with { Interval = AutoUpdateInterval.Weekly }));

        Assert.Equal(oldExe, await settings.GetAsync(RavenSettings.AutoUpdateTaskExecutable));
        settings.FailPreferences = false;
        var restarted = await ServiceAsync(settings, fake);
        await restarted.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.False(fake.Tasks.ContainsKey(LegacyName));
        Assert.Equal(Exe, await settings.GetAsync(RavenSettings.AutoUpdateTaskExecutable));
    }

    [Fact]
    public async Task FailedLegacyDeletion_AfterExecutableMoved_RetainsOwnershipEvidenceForRetry()
    {
        const string oldExe = @"D:\Old\Raven.exe";
        var fake = new FakeSchtasks { ExitCodes = { ["/Delete"] = 1 } };
        fake.Tasks[LegacyName] = AutoUpdateScheduler.BuildTaskXml(oldExe, AutoUpdateInterval.Daily, FakeSchtasks.UserSid);
        var settings = new FailingSettings(Enabled());
        await settings.SetAsync(RavenSettings.AutoUpdateTaskExecutable, oldExe);
        var service = await ServiceAsync(settings, fake);

        await Assert.ThrowsAsync<AutoUpdateScheduleException>(() => service.EnsureScheduledAsync(TestContext.Current.CancellationToken));

        Assert.Equal(oldExe, await settings.GetAsync(RavenSettings.AutoUpdateTaskExecutable));
        fake.ExitCodes.Clear();
        var restarted = await ServiceAsync(settings, fake);
        await restarted.EnsureScheduledAsync(TestContext.Current.CancellationToken);
        Assert.False(fake.Tasks.ContainsKey(LegacyName));
        Assert.Equal(Exe, await settings.GetAsync(RavenSettings.AutoUpdateTaskExecutable));
    }

    [Fact]
    public async Task CompensationProcessCannotStart_PreservesTheOriginalPreferencesWriteError()
    {
        var fake = new FakeSchtasks();
        var creates = 0;
        fake.OnCall = args =>
        {
            if (args[0] == "/Create" && ++creates == 2)
                throw new System.ComponentModel.Win32Exception(5, "Cannot start schtasks.");
        };
        var service = await ServiceAsync(new FailingSettings(Enabled()) { FailPreferences = true }, fake);

        var error = await Assert.ThrowsAsync<IOException>(() =>
            service.UpdateAsync(s => s with { Interval = AutoUpdateInterval.Weekly }));

        Assert.Equal("Preferences write failed.", error.Message);
        Assert.Equal(AutoUpdateInterval.Daily, service.Current.Interval);
    }

    [Fact]
    public async Task EquivalentExportedDefinition_WithSchedulerDefaults_DoesNotResetTheSchedule()
    {
        var fake = new FakeSchtasks();
        var task = XDocument.Parse(Definition(AutoUpdateInterval.Daily));
        task.Descendants(Ns + "StartBoundary").Single().Value = "2026-09-15T12:00:00";
        task.Descendants(Ns + "Interval").Single().Value = "PT24H";
        var settings = task.Descendants(Ns + "Settings").Single();
        settings.Add(new XElement(Ns + "Enabled", true), new XElement(Ns + "AllowHardTerminate", true),
            new XElement(Ns + "WakeToRun", false), new XElement(Ns + "RunOnlyIfIdle", false));
        settings.Element(Ns + "IdleSettings")!.Add(
            new XElement(Ns + "Duration", "PT10M"), new XElement(Ns + "WaitTimeout", "PT1H"));
        fake.Tasks[Name] = task.ToString();
        var service = await ServiceAsync(Enabled(), fake);

        await service.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain(fake.Calls, call => call[0] == "/Create");
        Assert.Contains(fake.Calls, call => call.SequenceEqual(new[] { "/Query", "/TN", Name, "/XML" }));
    }

    [Theory]
    [InlineData("UserId", "S-1-5-21-2000")]
    [InlineData("Command", @"C:\Other\Other.exe")]
    [InlineData("Arguments", "--something-else")]
    public async Task DisabledReconciliation_DoesNotDeleteAnUnrelatedCurrentOrLegacyTask(string element, string value)
    {
        var fake = new FakeSchtasks();
        var task = XDocument.Parse(Definition(AutoUpdateInterval.Daily));
        task.Descendants(Ns + element).Single().Value = value;
        fake.Tasks[Name] = task.ToString();
        fake.Tasks[LegacyName] = task.ToString();
        var service = await ServiceAsync(new AutoUpdateSettings(), fake);

        await service.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, fake.Tasks.Count);
        Assert.DoesNotContain(fake.Calls, call => call[0] == "/Delete");
        Assert.DoesNotContain(fake.Calls, call => call[0] == "/Create");
    }

    [Theory]
    [InlineData("Principals")]
    [InlineData("Actions")]
    public async Task LegacyTask_WithDuplicateDefinitionContainers_IsNotDeleted(string container)
    {
        var fake = new FakeSchtasks();
        var task = XDocument.Parse(Definition(AutoUpdateInterval.Daily));
        task.Root!.Add(new XElement(task.Root.Element(Ns + container)!));
        fake.Tasks[LegacyName] = task.ToString();
        var service = await ServiceAsync(Enabled(), fake);

        await service.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.True(fake.Tasks.ContainsKey(LegacyName));
    }

    [Fact]
    public async Task LegacyTask_WithMalformedXml_IsNotDeleted()
    {
        var fake = new FakeSchtasks();
        fake.Tasks[LegacyName] = "<Task>broken";
        var service = await ServiceAsync(Enabled(), fake);

        await service.EnsureScheduledAsync(TestContext.Current.CancellationToken);

        Assert.True(fake.Tasks.ContainsKey(LegacyName));
    }

    private static string Definition(AutoUpdateInterval interval) =>
        AutoUpdateScheduler.BuildTaskXml(Exe, interval, FakeSchtasks.UserSid);

    private static string Repetition(string xml) => XDocument.Parse(xml).Descendants(Ns + "Interval").Single().Value;

    private static AutoUpdateSettings Enabled() => new() { Enabled = true };

    private static async Task<AutoUpdateService> ServiceAsync(AutoUpdateSettings preferences, FakeSchtasks fake) =>
        await ServiceAsync(new FailingSettings(preferences), fake);

    private static async Task<AutoUpdateService> ServiceAsync(ISettingsStore settings, FakeSchtasks fake)
    {
        var service = new AutoUpdateService(settings, fake.CreateScheduler(), NullLogger<AutoUpdateService>.Instance);
        await service.InitializeAsync();
        return service;
    }

    private sealed class FailingSettings(AutoUpdateSettings preferences) : ISettingsStore
    {
        private readonly MemorySettingsStore _inner = new()
        {
            Values = { [RavenSettings.AutoUpdate.Key] = preferences, [RavenSettings.AutoUpdateTaskExecutable.Key] = Exe },
        };
        public bool FailPreferences { get; set; }
        public Task<T> GetAsync<T>(Setting<T> setting) => _inner.GetAsync(setting);
        public Task SetAsync<T>(Setting<T> setting, T value) =>
            FailPreferences && setting.Key == RavenSettings.AutoUpdate.Key
                ? Task.FromException(new IOException("Preferences write failed.")) : _inner.SetAsync(setting, value);
    }
}
