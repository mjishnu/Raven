using System.Runtime.InteropServices;
using System.Text.Json;
using Raven.Core.Installation;
using Raven.Models;

namespace Raven.Tests.AppAdapters;

public sealed class DownloadItemTests
{
    [Fact]
    public void VersionTarget_RoundTripsThroughTheItemAndGeneratedJsonContext()
    {
        const string json = """
            [{
              "ProductId": "a",
              "DownloadedFiles": [],
              "VersionTarget": {
                "Id": "selected-update",
                "Version": "2.3.0.0",
                "Architecture": "x86",
                "FileName": "Contoso_2.3.0.0_x86.msix"
              }
            }]
            """;
        var record = Assert.Single(JsonSerializer.Deserialize(json, DownloadRecord.JsonTypeInfo)!);

        var item = DownloadItem.FromRecord(record, TestLocalizer.Instance);
        var saved = JsonSerializer.Serialize(new List<DownloadRecord> { item.ToRecord() }, DownloadRecord.JsonTypeInfo);

        using var document = JsonDocument.Parse(saved);
        Assert.True(document.RootElement[0].TryGetProperty("VersionTarget", out var target));
        Assert.Equal(JsonValueKind.Object, target.ValueKind);
        Assert.Equal("selected-update", target.GetProperty("Id").GetString());
        Assert.Equal("2.3.0.0", target.GetProperty("Version").GetString());
        Assert.Equal("x86", target.GetProperty("Architecture").GetString());
        Assert.Equal("Contoso_2.3.0.0_x86.msix", target.GetProperty("FileName").GetString());
    }

    [Theory]
    [InlineData("""[{"ProductId":"a","DownloadedFiles":[]}]""")]
    [InlineData("""[{"ProductId":"a","DownloadedFiles":[],"VersionTarget":null}]""")]
    public void AutomaticOrLegacyJob_RoundTripsWithoutAVersionTarget(string json)
    {
        var record = Assert.Single(JsonSerializer.Deserialize(json, DownloadRecord.JsonTypeInfo)!);

        var item = DownloadItem.FromRecord(record, TestLocalizer.Instance);
        var saved = JsonSerializer.Serialize(new List<DownloadRecord> { item.ToRecord() }, DownloadRecord.JsonTypeInfo);

        using var document = JsonDocument.Parse(saved);
        Assert.True(document.RootElement[0].TryGetProperty("VersionTarget", out var target));
        Assert.Equal(JsonValueKind.Null, target.ValueKind);
    }

    [Fact]
    public void FailureReason_UsesTheRealClassifierThroughTheInjectedLocalizer()
    {
        var item = new DownloadItem(TestLocalizer.Instance)
        {
            LastInstallError = new PackageDeploymentException(DeploymentErrors.ErrorInstallConflictingPackage, null, "deployment", null),
        };
        Assert.Equal("Install_Error_ConflictingVersion", item.FailureReason);
    }

    [Fact]
    public void DeploymentError_KeepsItsClassification_AfterBeingStored()
    {
        const int conflictingPackage = DeploymentErrors.ErrorInstallConflictingPackage;
        var item = new DownloadItem(TestLocalizer.Instance){
            LastInstallError = new PackageDeploymentException(
                conflictingPackage,
                0x1234,
                "A higher version of this package is already installed.",
                new COMException("Install failed.", conflictingPackage)
            ),
        };

        // LastInstallError is rebuilt from the persisted copy on every read.
        var restored = Assert.IsType<PackageDeploymentException>(item.LastInstallError);
        Assert.Equal(conflictingPackage, restored.OuterHResult);
        Assert.Equal(0x1234, restored.ExtendedHResult);
        Assert.Equal("A higher version of this package is already installed.", restored.Message);
        Assert.True(DeploymentErrors.IsForceInstallable(restored));
    }
}
