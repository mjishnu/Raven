using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.Persistence;
using StoreListings.Library;

namespace Raven.Tests.Settings;

[Collection(ProxyManagerState.Name)]
public sealed class ProxyLegacyMigrationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "raven-proxy-migration-" + Guid.NewGuid().ToString("N"));
    private readonly System.Net.IWebProxy? _previousProxy = ProxyManager.Proxy;
    private string SettingsPath => Path.Combine(_directory, "LocalSettings.json");
    private static Setting<string> FutureSetting => new("FutureSetting", "", CoreJsonContext.Default.String);

    public void Dispose()
    {
        ProxyManager.Proxy = _previousProxy;
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SaveOrReset_ScrubsLegacySecretsAndPreservesTheRecoverableProxy(bool modern, bool reset)
    {
        var credentials = new Credentials();
        var settings = await SeedAsync(credentials, modern);
        var service = Create(settings, credentials);
        await service.InitializeAsync();
        var previous = service.Current;
        var desired = reset ? new ProxyConfig(ProxyMode.System)
            : new ProxyConfig(ProxyMode.Custom, "http://new.proxy:8080", "new-user", "new-secret");

        if (reset) await service.ResetToDefaultAsync();
        else await service.SetAsync(desired);

        Assert.Equal(desired, service.Current);
        var restarted = Create(new SettingsStore(SettingsPath), credentials);
        await restarted.InitializeAsync();
        Assert.Equal(desired, restarted.Current);
        foreach (var path in new[] { SettingsPath, SettingsPath + ".backup" })
        {
            var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            Assert.DoesNotContain("legacy-secret", json);
            Assert.DoesNotContain("active-secret", json);
            Assert.DoesNotContain("new-secret", json);
            Assert.DoesNotContain("ProxyUrl", json);
            Assert.DoesNotContain("ProxyMode", json);
            Assert.DoesNotContain("ProxyUsername", json);
            Assert.Equal("retained", await new SettingsStore(path).GetAsync(FutureSetting));
        }

        await File.WriteAllTextAsync(SettingsPath, "{truncated", TestContext.Current.CancellationToken);
        var recovered = Create(new SettingsStore(SettingsPath), credentials);
        await recovered.InitializeAsync();
        Assert.Equal(previous, recovered.Current);
        Assert.Equal("retained", await new SettingsStore(SettingsPath, readOnly: true).GetAsync(FutureSetting));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task InterruptedMigration_KeepsTheActiveAndRestartedConfigurationEqual(int failedWrite)
    {
        var credentials = new Credentials();
        var settings = await SeedAsync(credentials, modern: false);
        var writes = 0;
        var failing = new InterceptedStore(settings, () =>
        {
            if (++writes == failedWrite) throw new IOException("Injected interrupted migration");
        });
        var service = Create(failing, credentials);
        await service.InitializeAsync();
        var previous = service.Current;

        await Assert.ThrowsAsync<IOException>(() => service.SetAsync(
            new(ProxyMode.Custom, "http://new.proxy:8080", "new-user", "new-secret")));

        var restarted = Create(new SettingsStore(SettingsPath), credentials);
        await restarted.InitializeAsync();
        Assert.Equal(previous, service.Current);
        Assert.Equal(previous, restarted.Current);
        Assert.DoesNotContain("new-secret", credentials.Values.Values);
        if (failedWrite == 1) Assert.Empty(credentials.Values);
        else Assert.Equal("legacy-secret", Assert.Single(credentials.Values).Value);

        // A retry must finish rotating the legacy backup, even after the first checkpoint committed.
        await service.ResetToDefaultAsync();
        Assert.DoesNotContain("legacy-secret", await File.ReadAllTextAsync(SettingsPath, TestContext.Current.CancellationToken));
        Assert.DoesNotContain("legacy-secret", await File.ReadAllTextAsync(SettingsPath + ".backup", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadOnlyInitialization_LeavesLegacyFilesAndCredentialsUntouched()
    {
        var credentials = new Credentials();
        await SeedAsync(credentials, modern: false);
        var main = await File.ReadAllBytesAsync(SettingsPath, TestContext.Current.CancellationToken);
        var backup = await File.ReadAllBytesAsync(SettingsPath + ".backup", TestContext.Current.CancellationToken);

        var service = Create(new SettingsStore(SettingsPath, readOnly: true), credentials);
        await service.InitializeAsync();

        Assert.Equal("legacy-secret", service.Current.Password);
        Assert.Equal(main, await File.ReadAllBytesAsync(SettingsPath, TestContext.Current.CancellationToken));
        Assert.Equal(backup, await File.ReadAllBytesAsync(SettingsPath + ".backup", TestContext.Current.CancellationToken));
        Assert.Empty(credentials.Values);
    }

    [Theory]
    [InlineData("http://legacy-user:legacy-secret@legacy.proxy:8080")]
    [InlineData("http://legacy-user:legacy-secret/unfinished@legacy.proxy:8080")]
    public async Task InvalidSavedCustomDraft_NormalizesFallbackBeforeCheckpointing(string url)
    {
        var credentials = new Credentials();
        var settings = new SettingsStore(SettingsPath);
        await settings.SetAsync(RavenSettings.ProxyMode, "Custom");
        await settings.SetAsync(RavenSettings.ProxyUrl, url);
        var service = Create(settings, credentials);
        await service.InitializeAsync();
        var previous = service.Current;

        await service.ResetToDefaultAsync();

        Assert.DoesNotContain("legacy-secret", await File.ReadAllTextAsync(SettingsPath, TestContext.Current.CancellationToken));
        Assert.DoesNotContain("legacy-secret", await File.ReadAllTextAsync(SettingsPath + ".backup", TestContext.Current.CancellationToken));
        await File.WriteAllTextAsync(SettingsPath, "{broken", TestContext.Current.CancellationToken);
        var recovered = Create(new SettingsStore(SettingsPath), credentials);
        await recovered.InitializeAsync();
        Assert.Equal(previous, recovered.Current);
    }

    private async Task<SettingsStore> SeedAsync(Credentials credentials, bool modern)
    {
        var settings = new SettingsStore(SettingsPath);
        if (modern)
        {
            credentials.Values["active-key"] = "active-secret";
            await settings.SetAsync(RavenSettings.Proxy,
                new SavedProxySettings(ProxyMode.Custom, "http://active.proxy:8080", "active-user", "active-key"));
        }
        await settings.SetAsync(RavenSettings.ProxyMode, "None");
        await settings.SetAsync(RavenSettings.ProxyUrl, "http://legacy-user:legacy-secret@legacy.proxy:8080");
        await settings.SetAsync(RavenSettings.ProxyUsername, null);
        await settings.SetAsync(FutureSetting, "retained");
        return settings;
    }

    private static ProxyService Create(ISettingsStore settings, Credentials credentials) =>
        new(settings, NullLogger<ProxyService>.Instance, credentials);

    private sealed class Credentials : IProxyCredentials
    {
        public Dictionary<string, string> Values { get; } = [];
        public string? Read(string key) => Values.GetValueOrDefault(key);
        public void Save(string key, string password) => Values[key] = password;
        public void Remove(string key) => Values.Remove(key);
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
