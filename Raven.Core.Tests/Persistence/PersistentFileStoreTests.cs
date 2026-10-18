using Raven.Core.Persistence;

namespace Raven.Core.Tests.Persistence;

public sealed class PersistentFileStoreTests : IDisposable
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
        var store = new PersistentFileStore(FilePath);
        await store.WriteAsync("AppMarket", "US");
        await store.WriteAsync("CheckUpdatesOnStartup", true);
        await store.WriteAsync<DateTimeOffset?>("LastChecked", lastChecked);

        var reopened = new PersistentFileStore(FilePath);
        Assert.Equal("US", await reopened.ReadAsync<string>("AppMarket"));
        Assert.True(await reopened.ReadAsync<bool>("CheckUpdatesOnStartup"));
        Assert.Equal(lastChecked, await reopened.ReadAsync<DateTimeOffset?>("LastChecked"));
    }

    [Fact]
    public async Task MissingKeyReturnsDefault() =>
        Assert.Null(await new PersistentFileStore(FilePath).ReadAsync<string>("nope"));

    [Fact]
    public async Task CorruptFileWithoutBackup_StartsEmpty_AndKeepsTheCorruptCopy()
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(FilePath, "{ not json", TestContext.Current.CancellationToken);

        var store = new PersistentFileStore(FilePath);
        Assert.Null(await store.ReadAsync<string>("AppMarket"));
        Assert.True(File.Exists(FilePath + ".corrupted"));

        await store.WriteAsync("AppMarket", "GB");
        Assert.Equal("GB", await new PersistentFileStore(FilePath).ReadAsync<string>("AppMarket"));
    }

    [Fact]
    public async Task CorruptFileWithBackup_RecoversThePreviousState()
    {
        var store = new PersistentFileStore(FilePath);
        await store.WriteAsync("AppMarket", "US");   // file: US
        await store.WriteAsync("AppMarket", "GB");   // backup: US, file: GB
        await File.WriteAllTextAsync(FilePath, "{ not json", TestContext.Current.CancellationToken);

        Assert.Equal("US", await new PersistentFileStore(FilePath).ReadAsync<string>("AppMarket"));
    }

    [Fact]
    public async Task UnregisteredValueTypeThrowsNotSupported() =>
        await Assert.ThrowsAsync<NotSupportedException>(() => new PersistentFileStore(FilePath).WriteAsync("k", new Uri("https://x")));
}
