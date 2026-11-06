using Microsoft.Extensions.Logging.Abstractions;
using StoreListings.Library;

namespace Raven.Tests.Settings;

[Collection(ProxyManagerState.Name)]
public sealed class ProxyPersistenceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "raven-proxy-tests-" + Guid.NewGuid().ToString("N"));
    private readonly System.Net.IWebProxy? _previousProxy = ProxyManager.Proxy;
    private string SettingsPath => Path.Combine(_directory, "LocalSettings.json");

    public void Dispose()
    {
        ProxyManager.Proxy = _previousProxy;
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task InterruptedSave_NeverChangesTheProxyOnlyAfterRestart()
    {
        var persisted = new SettingsStore(SettingsPath);
        await persisted.SetAsync(RavenSettings.ProxyMode, "Custom");
        await persisted.SetAsync(RavenSettings.ProxyUrl, "http://127.0.0.1:18080");
        var writes = 0;
        var service = new ProxyService(new InterceptedStore(persisted, () =>
        {
            if (++writes == 2) throw new IOException("Interrupted proxy save");
        }), NullLogger<ProxyService>.Instance, new MemoryCredentials());
        await service.InitializeAsync();
        var before = service.Current;
        var desired = new ProxyConfig(ProxyMode.None, before.Url);
        var error = await Record.ExceptionAsync(() => service.SetAsync(desired));
        var restarted = new ProxyService(new SettingsStore(SettingsPath), NullLogger<ProxyService>.Instance);
        await restarted.InitializeAsync();

        Assert.Equal(error is null ? desired : before, service.Current);
        Assert.Equal(service.Current, restarted.Current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedSettingsWrite_PreservesPreviousCredentialsAndConfiguration(bool migrated)
    {
        var credentials = new MemoryCredentials();
        var persisted = await SeedLegacyAsync(credentials, migrated);
        var service = Create(persisted, credentials);
        await service.InitializeAsync();
        var before = service.Current;
        var expectedCredentials = credentials.Values.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
        var desired = new ProxyConfig(ProxyMode.Custom, "http://new.proxy:8080", "alice", "new-secret");

        using (new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAnyAsync<IOException>(() => service.SetAsync(desired));

        var restarted = Create(new SettingsStore(SettingsPath), credentials);
        await restarted.InitializeAsync();
        Assert.Equal(before, service.Current);
        Assert.Equal(before, restarted.Current);
        Assert.Equal(expectedCredentials, credentials.Values.OrderBy(pair => pair.Key, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedCredentialWrite_PreservesPreviousCredentialsAndConfiguration(bool migrated)
    {
        var credentials = new MemoryCredentials();
        var persisted = await SeedLegacyAsync(credentials, migrated);
        var service = Create(persisted, credentials);
        await service.InitializeAsync();
        var before = service.Current;
        var expectedCredentials = credentials.Values.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
        credentials.FailSaveAfterWrite = true;

        await Assert.ThrowsAsync<IOException>(() => service.SetAsync(
            new(ProxyMode.Custom, "http://new.proxy:8080", "alice", "new-secret")));

        var restarted = Create(new SettingsStore(SettingsPath), credentials);
        await restarted.InitializeAsync();
        Assert.Equal(before, service.Current);
        Assert.Equal(before, restarted.Current);
        Assert.Equal(expectedCredentials, credentials.Values.OrderBy(pair => pair.Key, StringComparer.Ordinal));
    }

    [Fact]
    public async Task CorruptSettings_RecoversThePreviousProxyAndItsPassword()
    {
        var credentials = new MemoryCredentials();
        var service = Create(new SettingsStore(SettingsPath), credentials);
        var previous = new ProxyConfig(ProxyMode.Custom, "http://first.proxy:8080", "alice", "first-secret");
        await service.SetAsync(previous);
        await service.SetAsync(new(ProxyMode.Custom, "http://second.proxy:8080", "bob", "second-secret"));
        await File.WriteAllTextAsync(SettingsPath, "{truncated", TestContext.Current.CancellationToken);

        var recovered = Create(new SettingsStore(SettingsPath), credentials);
        await recovered.InitializeAsync();

        Assert.Equal(previous, recovered.Current);
    }

    [Fact]
    public async Task SavesAcrossRestarts_PruneOnlyCredentialsOlderThanTheRecoverableBackup()
    {
        var credentials = new MemoryCredentials();
        var service = Create(new SettingsStore(SettingsPath), credentials);
        await service.SetAsync(new(ProxyMode.Custom, "http://first.proxy:8080", "alice", "first-secret"));
        var previous = new ProxyConfig(ProxyMode.Custom, "http://second.proxy:8080", "bob", "second-secret");
        await service.SetAsync(previous);
        var restarted = Create(new SettingsStore(SettingsPath), credentials);
        await restarted.InitializeAsync();
        await restarted.SetAsync(new(ProxyMode.Custom, "http://third.proxy:8080", "carol", "third-secret"));

        Assert.Collection(credentials.Values.Values.Order(),
            value => Assert.Equal("second-secret", value),
            value => Assert.Equal("third-secret", value));
        await File.WriteAllTextAsync(SettingsPath, "{truncated", TestContext.Current.CancellationToken);
        var recovered = Create(new SettingsStore(SettingsPath), credentials);
        await recovered.InitializeAsync();
        Assert.Equal(previous, recovered.Current);
    }

    [Fact]
    public async Task SuccessfulSave_ReloadsAllFieldsAndKeepsPasswordsOutOfSettings()
    {
        var credentials = new MemoryCredentials();
        var persisted = await SeedLegacyAsync(credentials);
        var service = Create(persisted, credentials);
        await service.InitializeAsync();
        var desired = new ProxyConfig(ProxyMode.Custom, "socks5://new.proxy:1080", "alice", "new-secret");

        await service.SetAsync(desired);

        var restarted = Create(new SettingsStore(SettingsPath, readOnly: true), credentials);
        await restarted.InitializeAsync();
        Assert.Equal(desired, service.Current);
        Assert.Equal(desired, restarted.Current);
        Assert.Collection(credentials.Values.Values.Order(),
            value => Assert.Equal("new-secret", value),
            value => Assert.Equal("old-secret", value));
        var json = await File.ReadAllTextAsync(SettingsPath, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("old-secret", json);
        Assert.DoesNotContain("new-secret", json);
    }

    [Theory]
    [InlineData(ProxyMode.System)]
    [InlineData(ProxyMode.None)]
    public async Task InactiveDraftWithInlineCredentials_RoundTripsWithoutPlaintextPassword(ProxyMode mode)
    {
        var credentials = new MemoryCredentials();
        var service = Create(new SettingsStore(SettingsPath), credentials);

        await service.SetAsync(new(mode, "http://alice:secret@proxy:8080"));

        var restarted = Create(new SettingsStore(SettingsPath), credentials);
        await restarted.InitializeAsync();
        Assert.Equal(new ProxyConfig(mode, "http://proxy:8080", "alice", "secret"), service.Current);
        Assert.Equal(service.Current, restarted.Current);
        var json = await File.ReadAllTextAsync(SettingsPath, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("secret", json);
        Assert.DoesNotContain("alice:", json);
        Assert.Equal("secret", Assert.Single(credentials.Values).Value);
    }

    [Theory]
    [InlineData(ProxyMode.System, "http://alice:sec#ret@proxy:8080", "http://proxy:8080", "sec#ret")]
    [InlineData(ProxyMode.None, "http://alice:sec#ret@proxy:8080", "http://proxy:8080", "sec#ret")]
    [InlineData(ProxyMode.System, "http://alice:sec/ret@proxy:8080", "http://proxy:8080", "sec/ret")]
    [InlineData(ProxyMode.None, "http://alice:sec/ret@proxy:8080", "http://proxy:8080", "sec/ret")]
    [InlineData(ProxyMode.System, "http://alice:sec?ret@proxy:8080", "http://proxy:8080", "sec?ret")]
    [InlineData(ProxyMode.None, "http://alice:sec?ret@proxy:8080", "http://proxy:8080", "sec?ret")]
    [InlineData(ProxyMode.System, "alice:sec://ret@proxy:8080", "proxy:8080", "sec://ret")]
    [InlineData(ProxyMode.None, "alice:sec://ret@proxy:8080", "proxy:8080", "sec://ret")]
    public async Task MalformedInactiveCredentials_AreOnlySavedInTheCredentialStore(ProxyMode mode, string url, string sanitized, string password)
    {
        var credentials = new MemoryCredentials();
        var store = new SettingsStore(SettingsPath);
        var service = Create(store, credentials);

        await service.SetAsync(new(mode, url));

        var saved = await store.GetAsync(RavenSettings.Proxy);
        Assert.NotNull(saved);
        Assert.Equal(sanitized, saved.Url);
        Assert.Equal("alice", saved.Username);
        Assert.Equal(password, Assert.Single(credentials.Values).Value);
        var restarted = Create(new SettingsStore(SettingsPath), credentials);
        await restarted.InitializeAsync();
        Assert.Equal(new ProxyConfig(mode, sanitized, "alice", password), restarted.Current);
        var json = await File.ReadAllTextAsync(SettingsPath, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("sec", json);
        Assert.DoesNotContain("ret", json);
    }

    [Fact]
    public async Task CredentialCleanupFailure_DoesNotTurnACommittedSaveIntoAFailure()
    {
        var credentials = new MemoryCredentials();
        var persisted = await SeedLegacyAsync(credentials, migrated: true);
        var service = Create(persisted, credentials);
        await service.InitializeAsync();
        credentials.FailRemoveKey = "alice";
        var desired = new ProxyConfig(ProxyMode.Custom, "http://new.proxy:8080", "bob", "new-secret");

        await service.SetAsync(desired);

        var restarted = Create(new SettingsStore(SettingsPath), credentials);
        await restarted.InitializeAsync();
        Assert.Equal(desired, service.Current);
        Assert.Equal(desired, restarted.Current);
    }

    [Fact]
    public async Task Reset_RetainsOnlyTheRecoverableBackupPasswordUntilTheBackupIsReplaced()
    {
        var credentials = new MemoryCredentials();
        var persisted = await SeedLegacyAsync(credentials);
        var service = Create(persisted, credentials);
        await service.InitializeAsync();

        await service.ResetToDefaultAsync();

        var restarted = Create(new SettingsStore(SettingsPath), credentials);
        await restarted.InitializeAsync();
        Assert.Equal(new ProxyConfig(ProxyMode.System), restarted.Current);
        Assert.Equal("old-secret", Assert.Single(credentials.Values).Value);
        await File.WriteAllTextAsync(SettingsPath, "{truncated", TestContext.Current.CancellationToken);
        var recovered = Create(new SettingsStore(SettingsPath), credentials);
        await recovered.InitializeAsync();
        Assert.Equal(new ProxyConfig(ProxyMode.Custom, "http://old.proxy:8080", "alice", "old-secret"), recovered.Current);

        // Replacing the recovered configuration and its backup eventually retires its password.
        await recovered.ResetToDefaultAsync();
        await recovered.ResetToDefaultAsync();
        Assert.Empty(credentials.Values);
    }

    [Fact]
    public async Task InitializingLegacySettings_ReadsCredentialsWithoutChangingTheFile()
    {
        var credentials = new MemoryCredentials();
        await SeedLegacyAsync(credentials);
        var before = await File.ReadAllBytesAsync(SettingsPath, TestContext.Current.CancellationToken);
        var service = Create(new SettingsStore(SettingsPath, readOnly: true), credentials);
        await service.InitializeAsync();

        Assert.Equal(new ProxyConfig(ProxyMode.Custom, "http://old.proxy:8080", "alice", "old-secret"), service.Current);
        Assert.Equal(before, await File.ReadAllBytesAsync(SettingsPath, TestContext.Current.CancellationToken));
        Assert.Equal("old-secret", Assert.Single(credentials.Values).Value);
    }

    [Fact]
    public async Task EmptyPassword_RoundTripsAsNoPassword()
    {
        var credentials = new MemoryCredentials();
        var service = Create(new SettingsStore(SettingsPath), credentials);
        await service.SetAsync(new(ProxyMode.Custom, "http://proxy:8080", "alice", ""));
        var restarted = Create(new SettingsStore(SettingsPath), credentials);
        await restarted.InitializeAsync();

        Assert.Equal(new ProxyConfig(ProxyMode.Custom, "http://proxy:8080", "alice"), service.Current);
        Assert.Equal(service.Current, restarted.Current);
    }

    [Fact]
    public async Task ConcurrentSaves_PreserveTheLastConfigurationAndItsPassword()
    {
        var credentials = new MemoryCredentials();
        var persisted = await SeedLegacyAsync(credentials);
        var gated = new GatedStore(persisted);
        var service = Create(gated, credentials);
        await service.InitializeAsync();
        var first = service.SetAsync(new(ProxyMode.Custom, "http://first.proxy:8080", "alice", "first-secret"));
        await gated.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
        var desired = new ProxyConfig(ProxyMode.Custom, "http://last.proxy:8080", "bob", "last-secret");
        var last = service.SetAsync(desired);
        var initialize = service.InitializeAsync();
        try { Assert.False(last.IsCompleted); }
        finally { gated.Release.TrySetResult(); }
        await Task.WhenAll(first, last, initialize);
        var restarted = Create(new SettingsStore(SettingsPath), credentials);
        await restarted.InitializeAsync();

        Assert.Equal(desired, service.Current);
        Assert.Equal(desired, restarted.Current);
        Assert.Collection(credentials.Values.Values.Order(),
            value => Assert.Equal("first-secret", value),
            value => Assert.Equal("last-secret", value));
    }

    private sealed class GatedStore(ISettingsStore inner) : ISettingsStore
    {
        private int _writes;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<T> GetAsync<T>(Setting<T> setting) => inner.GetAsync(setting);
        public async Task SetAsync<T>(Setting<T> setting, T value)
        {
            if (Interlocked.Increment(ref _writes) == 1)
            {
                Started.SetResult();
                await Release.Task;
            }
            await inner.SetAsync(setting, value);
        }
    }

    private async Task<SettingsStore> SeedLegacyAsync(MemoryCredentials credentials, bool migrated = false)
    {
        var settings = new SettingsStore(SettingsPath);
        await settings.SetAsync(RavenSettings.ProxyMode, "Custom");
        await settings.SetAsync(RavenSettings.ProxyUrl, "http://old.proxy:8080");
        await settings.SetAsync(RavenSettings.ProxyUsername, "alice");
        credentials.Values["alice"] = "old-secret";
        if (migrated)
        {
            var service = Create(settings, credentials);
            await service.InitializeAsync();
            await service.SetAsync(service.Current);
        }
        return settings;
    }

    private static ProxyService Create(ISettingsStore settings, MemoryCredentials credentials) =>
        new(settings, NullLogger<ProxyService>.Instance, credentials);

    private sealed class MemoryCredentials : IProxyCredentials
    {
        public Dictionary<string, string> Values { get; } = [];
        public bool FailSaveAfterWrite { get; set; }
        public string? FailRemoveKey { get; set; }
        public string? Read(string key) => Values.GetValueOrDefault(key);
        public void Save(string key, string password)
        {
            Values[key] = password;
            if (FailSaveAfterWrite) throw new IOException("Credential write failed");
        }
        public void Remove(string key)
        {
            if (key == FailRemoveKey) throw new IOException("Credential cleanup failed");
            Values.Remove(key);
        }
    }

    private sealed class InterceptedStore(ISettingsStore inner, Action beforeWrite) : ISettingsStore
    {
        public Task<T> GetAsync<T>(Setting<T> setting) => inner.GetAsync(setting);
        public Task SetAsync<T>(Setting<T> setting, T value)
        {
            beforeWrite();
            return inner.SetAsync(setting, value);
        }
    }
}
