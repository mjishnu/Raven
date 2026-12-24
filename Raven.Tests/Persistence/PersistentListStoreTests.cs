using Raven.Tests.AppAdapters;
using System.Text.Json.Nodes;
using Raven.Core.Persistence;
using Raven.Core.Downloads;
using Raven.Models;
using StoreListings.Library;

namespace Raven.Tests.Persistence;

public sealed class PersistentListStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "raven-tests-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_dir, "Downloads.json");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    // A Downloads.json as the current release writes it; existing users' lists must keep loading.
    private const string TodaysDownloadsJson = """
        [
          {
            "LastAccessedAt": "2026-10-17T23:39:50.5618258+05:30",
            "StoreVersion": null,
            "ProductId": "9NBLGGH5L9XT",
            "RevisionId": "2026-08-12T08:45:57.7761876Z",
            "Title": "Instagram",
            "LogoUrl": "https://store-images.s-microsoft.com/image/apps.1",
            "PublisherName": "Instagram",
            "Status": 7,
            "DownloadedFiles": [
              {
                "Path": "C:\\Users\\u\\AppData\\Local\\Raven\\Downloads\\Instagram\\Facebook.InstagramBeta_42.0.23.0_neutral_~_8xx8rvfyw5nnt.msixbundle",
                "Hash": "CGwoSgSLC0hZv3XqC2FND/x/aXM=",
                "IsMainPackage": true
              }
            ],
            "InstallerType": 0,
            "WasDownloadOnly": false,
            "IgnoreDependencyFilter": false,
            "InstallDependenciesSeparately": false,
            "PackageFamilyName": "Facebook.InstagramBeta_8xx8rvfyw5nnt",
            "DownloadPath": "C:\\Users\\u\\AppData\\Local\\Raven\\Downloads\\Instagram",
            "PersistedError": null
          }
        ]
        """;

    private PersistentListStore<DownloadRecord> CreateStore(bool readOnly = false) =>
        new(FilePath, DownloadRecord.JsonTypeInfo, readOnly);

    [Fact]
    public async Task BulkUpdateOrigin_SurvivesSavingAndReloading()
    {
        var item = new DownloadItem(TestLocalizer.Instance)
        {
            ProductId = "bulk-update", Status = DownloadStatus.Failed, IsFromUpdateFlow = true,
            LastInstallError = new IOException("Update failed"),
        };
        await CreateStore().SaveAsync([item.ToRecord()]);

        var restored = DownloadItem.FromRecord(Assert.Single(await CreateStore().LoadAsync()), TestLocalizer.Instance);

        Assert.True(restored.IsFromUpdateFlow);
        Assert.Equal("Update failed", restored.LastInstallError!.Message);
    }

    [Fact]
    public async Task FailedDownloadStage_SurvivesSavingAndReloading()
    {
        var record = new DownloadRecord
        {
            ProductId = "download-only", WasDownloadOnly = true, IgnoreDependencyFilter = true,
            PersistedError = InstallFailureInfo.FromException(new IOException("Transfer failed"), Raven.Core.Jobs.PackageJobStage.Download),
        };
        await CreateStore().SaveAsync([record]);
        var restored = Assert.Single(await CreateStore().LoadAsync());
        Assert.Equal(Raven.Core.Jobs.PackageJobStage.Download, restored.PersistedError!.Stage);
        Assert.Equal("Transfer failed", restored.PersistedError.Message);
        Assert.True(restored.WasDownloadOnly);
        Assert.True(restored.IgnoreDependencyFilter);
    }

    [Fact]
    public async Task TodaysDownloadsJson_WithStoredInstallError_LoadsIntoTheNewRecord()
    {
        var json = JsonNode.Parse(TodaysDownloadsJson)!;
        json[0]!["PersistedError"] = new JsonObject
        {
            ["ExceptionType"] = "PackageDeploymentException", ["Message"] = "stored deployment error",
            ["HResult"] = -2146233079, ["InnerHResult"] = DeploymentErrors.ErrorInstallConflictingPackage,
            ["ExtendedHResult"] = 0x1234,
        };
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(FilePath, json.ToJsonString(), TestContext.Current.CancellationToken);
        var record = Assert.Single(await CreateStore().LoadAsync());
        var item = DownloadItem.FromRecord(record, TestLocalizer.Instance);
        var error = Assert.IsType<PackageDeploymentException>(item.LastInstallError);
        Assert.Equal(DeploymentErrors.ErrorInstallConflictingPackage, error.OuterHResult);
        Assert.Equal(0x1234, error.ExtendedHResult);
        Assert.Same(error, item.LastInstallError);
        Assert.Single(record.DownloadedFiles);
    }

    [Fact]
    public async Task TodaysDownloadsJson_Loads()
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(FilePath, TodaysDownloadsJson, TestContext.Current.CancellationToken);

        var item = Assert.Single(await CreateStore().LoadAsync());

        Assert.Equal("9NBLGGH5L9XT", item.ProductId);
        Assert.Equal("Instagram", item.Title);
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(InstallerType.Packaged, item.InstallerType);
        Assert.False(item.IsFromUpdateFlow);
        Assert.Equal("Facebook.InstagramBeta_8xx8rvfyw5nnt", item.PackageFamilyName);
        var file = Assert.Single(item.DownloadedFiles);
        Assert.Equal("CGwoSgSLC0hZv3XqC2FND/x/aXM=", file.Hash);
        Assert.True(file.IsMainPackage);
    }

    [Fact]
    public async Task SavingTodaysDownloadsJson_KeepsRetainedKeysAndValues()
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(FilePath, TodaysDownloadsJson, TestContext.Current.CancellationToken);
        var store = CreateStore();

        await store.SaveAsync(await store.LoadAsync());

        var expected = JsonNode.Parse(TodaysDownloadsJson)!;
        expected[0]!.AsObject().Remove("StoreVersion"); // R2.3 removes this obsolete field.
        var actual = JsonNode.Parse(await File.ReadAllTextAsync(FilePath, TestContext.Current.CancellationToken))!;
        Assert.True(actual[0]!.AsObject().TryGetPropertyValue("VersionTarget", out var target));
        Assert.Null(target); // Legacy jobs stay automatic.
        actual[0]!.AsObject().Remove("VersionTarget");
        Assert.False(actual[0]!["IsFromUpdateFlow"]!.GetValue<bool>());
        actual[0]!.AsObject().Remove("IsFromUpdateFlow");
        // Saving rewrites the offset to the local time zone; only the instant must survive.
        Assert.Equal(expected[0]!["LastAccessedAt"]!.GetValue<DateTimeOffset>().UtcDateTime,
            actual[0]!["LastAccessedAt"]!.GetValue<DateTimeOffset>().UtcDateTime);
        expected[0]!.AsObject().Remove("LastAccessedAt");
        actual[0]!.AsObject().Remove("LastAccessedAt");
        Assert.Equal(expected.ToJsonString(), actual.ToJsonString());
    }

    [Fact]
    public async Task ACorruptList_FallsBackToTheBackup()
    {
        var store = CreateStore();
        await store.SaveAsync([new DownloadRecord { ProductId = "a", Title = "A" }]);
        await store.SaveAsync([new DownloadRecord { ProductId = "b", Title = "B" }]);
        await File.WriteAllTextAsync(FilePath, "[{\"ProductId\":", TestContext.Current.CancellationToken);

        Assert.Equal("a", Assert.Single(await CreateStore().LoadAsync()).ProductId);
    }

    [Fact]
    public async Task FailedSave_KeepsTheLastPersistedListInMemoryAndOnDisk()
    {
        var store = CreateStore();
        await store.SaveAsync([new DownloadRecord { ProductId = "saved" }]);
        var before = await File.ReadAllBytesAsync(FilePath, TestContext.Current.CancellationToken);

        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAnyAsync<IOException>(() => store.SaveAsync([new DownloadRecord { ProductId = "failed" }]));

        Assert.Equal("saved", Assert.Single(await store.LoadAsync()).ProductId);
        Assert.Equal(before, await File.ReadAllBytesAsync(FilePath, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(FilePath + ".backup"));
    }

    [Fact]
    public async Task ReadOnly_LoadsTheFileButRefusesToSave()
    {
        await CreateStore().SaveAsync([new DownloadRecord { ProductId = "a", Title = "A" }]);
        var before = await File.ReadAllTextAsync(FilePath, TestContext.Current.CancellationToken);
        var readOnly = CreateStore(readOnly: true);

        Assert.Equal("a", Assert.Single(await readOnly.LoadAsync()).ProductId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => readOnly.SaveAsync([new DownloadRecord { ProductId = "b" }]));

        Assert.Equal(before, await File.ReadAllTextAsync(FilePath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadOnly_LeavesACorruptFileInPlace()
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(FilePath, "{not json", TestContext.Current.CancellationToken);

        Assert.Empty(await CreateStore(readOnly: true).LoadAsync());

        Assert.True(File.Exists(FilePath));
        Assert.False(File.Exists(FilePath + ".corrupted"));
    }
}
