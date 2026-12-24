namespace Raven.Tests.Settings;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "raven-tests-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_dir, "LocalSettings.json");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task WrittenValuesSurviveANewInstance()
    {
        var lastChecked = new DateTimeOffset(2026, 10, 16, 0, 0, 0, TimeSpan.Zero);
        var store = new SettingsStore(FilePath);
        await store.SetAsync(RavenSettings.Market, "US");
        await store.SetAsync(RavenSettings.CheckForAppUpdatesOnStartup, false);
        await store.SetAsync<DateTimeOffset?>(RavenSettings.LastAppUpdateCheck, lastChecked);

        var reopened = new SettingsStore(FilePath);
        Assert.Equal("US", await reopened.GetAsync(RavenSettings.Market));
        Assert.False(await reopened.GetAsync(RavenSettings.CheckForAppUpdatesOnStartup));
        Assert.Equal(lastChecked, await reopened.GetAsync(RavenSettings.LastAppUpdateCheck));
    }

    [Fact]
    public async Task MissingSettings_ReturnTheirDefaults()
    {
        var store = new SettingsStore(FilePath);
        Assert.Null(await store.GetAsync(RavenSettings.Theme));
        Assert.True(await store.GetAsync(RavenSettings.CheckForAppUpdatesOnStartup));
        Assert.Null(await store.GetAsync(RavenSettings.LastAppUpdateCheck));
    }

    [Fact]
    public async Task CorruptFileWithoutBackup_StartsEmpty_AndKeepsTheCorruptCopy()
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(FilePath, "{ not json", TestContext.Current.CancellationToken);

        var store = new SettingsStore(FilePath);
        Assert.Null(await store.GetAsync(RavenSettings.Market));
        Assert.True(File.Exists(FilePath + ".corrupted"));

        await store.SetAsync(RavenSettings.Market, "GB");
        Assert.Equal("GB", await new SettingsStore(FilePath).GetAsync(RavenSettings.Market));
    }

    [Fact]
    public async Task CorruptFileWithBackup_RecoversThePreviousState()
    {
        var store = new SettingsStore(FilePath);
        await store.SetAsync(RavenSettings.Market, "US");   // file: US
        await store.SetAsync(RavenSettings.Market, "GB");   // backup: US, file: GB
        await File.WriteAllTextAsync(FilePath, "{ not json", TestContext.Current.CancellationToken);

        Assert.Equal("US", await new SettingsStore(FilePath).GetAsync(RavenSettings.Market));
    }

    [Fact]
    public async Task TruncatedFile_IsQuarantined_AndTheBackupIsUsed()
    {
        await WriteTwiceAsync();   // backup: US, file: GB
        var json = await File.ReadAllTextAsync(FilePath, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(FilePath, json[..(json.Length / 2)], TestContext.Current.CancellationToken);

        Assert.Equal("US", await new SettingsStore(FilePath).GetAsync(RavenSettings.Market));
        Assert.True(File.Exists(FilePath + ".corrupted"));
    }

    [Fact]
    public async Task EmptyFile_IsTreatedAsCorrupt_AndTheBackupIsUsed()
    {
        await WriteTwiceAsync();
        await File.WriteAllTextAsync(FilePath, string.Empty, TestContext.Current.CancellationToken);

        Assert.Equal("US", await new SettingsStore(FilePath).GetAsync(RavenSettings.Market));
    }

    [Fact]
    public async Task MissingFile_WithABackup_LoadsTheBackup()
    {
        await WriteTwiceAsync();
        File.Delete(FilePath);

        Assert.Equal("US", await new SettingsStore(FilePath).GetAsync(RavenSettings.Market));
    }

    [Fact]
    public async Task SharingViolation_IsRetried_AndNeverQuarantinesTheFile()
    {
        await new SettingsStore(FilePath).SetAsync(RavenSettings.Market, "US");
        var handle = new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var read = new SettingsStore(FilePath).GetAsync(RavenSettings.Market);
        await Task.Delay(150, TestContext.Current.CancellationToken);
        await handle.DisposeAsync();

        Assert.Equal("US", await read);
        Assert.False(File.Exists(FilePath + ".corrupted"));
    }

    [Fact]
    public async Task ALockThatOutlastsTheRetries_ReadsTheDefault_RefusesWrites_AndLeavesTheFileAlone()
    {
        await new SettingsStore(FilePath).SetAsync(RavenSettings.Market, "US");
        var before = await File.ReadAllBytesAsync(FilePath, TestContext.Current.CancellationToken);
        var store = new SettingsStore(FilePath);
        using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(await store.GetAsync(RavenSettings.Market));
            await Assert.ThrowsAnyAsync<IOException>(() => store.SetAsync(RavenSettings.Market, "GB"));
        }

        Assert.Equal("US", await store.GetAsync(RavenSettings.Market));

        Assert.False(File.Exists(FilePath + ".corrupted"));
        Assert.Equal(before, await File.ReadAllBytesAsync(FilePath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AFileAnotherProcessHasOpenForWriting_CanStillBeRead()
    {
        await new SettingsStore(FilePath).SetAsync(RavenSettings.Market, "US");
        using var writer = new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);

        Assert.Equal("US", await new SettingsStore(FilePath).GetAsync(RavenSettings.Market));
    }

    [Fact]
    public async Task Writing_ReplacesTheFile_WhileAnotherProcessIsReadingIt()
    {
        await WriteTwiceAsync();
        using var reader = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        await new SettingsStore(FilePath).SetAsync(RavenSettings.Market, "FR");

        Assert.Equal("FR", await new SettingsStore(FilePath).GetAsync(RavenSettings.Market));
        Assert.Equal("GB", await new SettingsStore(FilePath + ".backup").GetAsync(RavenSettings.Market));
        Assert.Equal(["LocalSettings.json", "LocalSettings.json.backup"], Directory.GetFiles(_dir).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task ReadOnly_ReadsTheBackup_WithoutMovingOrWritingAnything()
    {
        await WriteTwiceAsync();
        await File.WriteAllTextAsync(FilePath, "{ not json", TestContext.Current.CancellationToken);

        var store = new SettingsStore(FilePath, readOnly: true);

        Assert.Equal("US", await store.GetAsync(RavenSettings.Market));
        Assert.False(File.Exists(FilePath + ".corrupted"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetAsync(RavenSettings.Market, "FR"));
        Assert.Equal("{ not json", await File.ReadAllTextAsync(FilePath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadOnly_OnAMissingFile_CreatesNothing()
    {
        Assert.Null(await new SettingsStore(FilePath, readOnly: true).GetAsync(RavenSettings.Market));
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public async Task FailedWrite_KeepsTheLastPersistedSettingsInMemoryAndOnDisk()
    {
        var store = new SettingsStore(FilePath);
        await store.SetAsync(RavenSettings.Market, "US");
        var before = await File.ReadAllBytesAsync(FilePath, TestContext.Current.CancellationToken);

        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAnyAsync<IOException>(() => store.SetAsync(RavenSettings.Market, "GB"));

        Assert.Equal("US", await store.GetAsync(RavenSettings.Market));
        Assert.Equal(before, await File.ReadAllBytesAsync(FilePath, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(FilePath + ".backup"));
        await store.SetAsync(RavenSettings.Theme, "Dark");
        Assert.Equal("US", await new SettingsStore(FilePath).GetAsync(RavenSettings.Market));
    }

    private async Task WriteTwiceAsync()
    {
        var store = new SettingsStore(FilePath);
        await store.SetAsync(RavenSettings.Market, "US");
        await store.SetAsync(RavenSettings.Market, "GB");
    }
}
