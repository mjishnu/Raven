namespace Raven.Tests.Updates;

public sealed class SelfUpdateMaintenanceTests
{
    [Fact]
    public async Task InstallOwnedRecovery_IsReportedAndRetainedWithoutTemporaryFailureMarker()
    {
        using var fixture = new SelfUpdateFixture();
        var app = fixture.DirectoryPath("app");
        var workspace = fixture.DirectoryPath("staging");
        var transaction = fixture.DirectoryPath(Path.Combine(app, SelfUpdateFiles.TransactionsFolder, Guid.NewGuid().ToString("N")));
        File.WriteAllText(Path.Combine(transaction, SelfUpdateFiles.WorkspaceMarker), "owned");
        File.WriteAllText(Path.Combine(transaction, "completed"), "");
        File.WriteAllText(Path.Combine(transaction, "recovery-required"), "backup");
        var options = new SelfUpdateOptions { ApplicationDirectory = app, WorkspaceRoot = workspace };
        var maintenance = new SelfUpdateMaintenance(options, new SelfUpdateFiles());

        await maintenance.CleanupAsync(TestContext.Current.CancellationToken);
        Assert.True(maintenance.HasFailure);
        maintenance.AcknowledgeFailure();
        Assert.True(Directory.Exists(transaction));
        Assert.True(File.Exists(Path.Combine(transaction, "recovery-required")));
    }

    [Fact]
    public async Task CompletedInstallTransaction_IsCleanedAfterUpdaterExit()
    {
        using var fixture = new SelfUpdateFixture();
        var app = fixture.DirectoryPath("app");
        var workspace = fixture.DirectoryPath("staging");
        var transaction = fixture.DirectoryPath(Path.Combine(app, SelfUpdateFiles.TransactionsFolder, Guid.NewGuid().ToString("N")));
        File.WriteAllText(Path.Combine(transaction, SelfUpdateFiles.WorkspaceMarker), "owned");
        File.WriteAllText(Path.Combine(transaction, "completed"), "");
        File.WriteAllText(Path.Combine(transaction, "old-helper.exe"), "old");
        var maintenance = new SelfUpdateMaintenance(new SelfUpdateOptions { ApplicationDirectory = app, WorkspaceRoot = workspace }, new SelfUpdateFiles());

        await maintenance.CleanupAsync(TestContext.Current.CancellationToken);

        Assert.False(Directory.Exists(transaction));
        Assert.False(maintenance.HasFailure);
    }
}
