namespace Raven.Tests.Updates;

public sealed class SelfUpdateFilesTests
{
    [Fact]
    public void ReparseAncestorAboveInstallRoot_IsRejected()
    {
        using var fixture = new SelfUpdateFixture();
        var parent = fixture.DirectoryPath("physical-parent");
        Directory.CreateDirectory(Path.Combine(parent, "install"));
        var link = fixture.Junction("linked-parent", parent);

        Assert.Throws<InvalidDataException>(() => new SelfUpdateFiles().ResolveFile(Path.Combine(link, "install"), "Raven.exe"));
    }

    [Fact]
    public void LinkedWorkspace_ReturnsFalse_AndLeavesTargetAlone()
    {
        using var fixture = new SelfUpdateFixture();
        var target = fixture.DirectoryPath("target");
        File.WriteAllText(Path.Combine(target, SelfUpdateFiles.WorkspaceMarker), "owned");
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");
        var link = fixture.Junction(Guid.NewGuid().ToString("N"), target);
        Assert.False(new SelfUpdateFiles().TryDeleteWorkspace(link));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "keep.txt")));
    }

    [Fact]
    public async Task StartupCleanup_RemovesCompletedRunnerAndPayload_LeavesUnownedAndActiveWorkspaces()
    {
        using var fixture = new SelfUpdateFixture();
        var completed = Owned(fixture.Root);
        File.WriteAllText(Path.Combine(completed, "completed"), string.Empty);
        Directory.CreateDirectory(Path.Combine(completed, "runner"));
        File.WriteAllText(Path.Combine(completed, "runner", "Raven.Updater.exe"), "temp runner");
        var active = Owned(fixture.Root);
        File.WriteAllText(Path.Combine(active, "completed"), string.Empty);
        using var lease = new FileStream(Path.Combine(active, "lease"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var unrelated = Path.Combine(fixture.Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(unrelated);
        File.WriteAllText(Path.Combine(unrelated, "personal.txt"), "keep");
        var fresh = Owned(fixture.Root);
        var recovery = Owned(fixture.Root);
        File.WriteAllText(Path.Combine(recovery, "completed"), string.Empty);
        File.WriteAllText(Path.Combine(recovery, "recovery-required"), "backup");

        await new SelfUpdateFiles().CleanupWorkspacesAsync(fixture.Root, TestContext.Current.CancellationToken);

        Assert.False(Directory.Exists(completed));
        Assert.True(Directory.Exists(active));
        Assert.True(Directory.Exists(fresh));
        Assert.True(Directory.Exists(recovery));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(unrelated, "personal.txt")));
    }

    [Fact]
    public async Task StartupCleanup_RemovesStaleOwnedFailedDownloads()
    {
        using var fixture = new SelfUpdateFixture();
        var abandoned = Owned(fixture.Root);
        Directory.SetCreationTimeUtc(abandoned, DateTime.UtcNow.AddDays(-2));
        File.WriteAllText(Path.Combine(abandoned, "release.zip"), "partial");
        await new SelfUpdateFiles().CleanupWorkspacesAsync(fixture.Root, TestContext.Current.CancellationToken);
        Assert.False(Directory.Exists(abandoned));
    }

    [Fact]
    public void LockedRunner_DoesNotLoseTheOwnershipMarker_AndCanBeCleanedLater()
    {
        using var fixture = new SelfUpdateFixture();
        var workspace = Owned(fixture.Root);
        var runner = Path.Combine(workspace, "Raven.Updater.exe");
        var files = new SelfUpdateFiles();
        using (var locked = new FileStream(runner, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(files.TryDeleteWorkspace(workspace));
            Assert.True(File.Exists(Path.Combine(workspace, SelfUpdateFiles.WorkspaceMarker)));
        }
        Assert.True(files.TryDeleteWorkspace(workspace));
        Assert.False(Directory.Exists(workspace));
    }

    [Fact]
    public void WritabilityProbe_UsesOnlyATemporaryFile()
    {
        using var fixture = new SelfUpdateFixture();
        Assert.True(new Raven.Updater.UpdaterRuntime().IsTargetWritable(fixture.Root));
        Assert.Empty(Directory.GetFileSystemEntries(fixture.Root));
    }

    [Fact]
    public void ProcessWait_ContinuesUntilEveryMatchingExecutableHasExited()
    {
        var calls = 0;
        var waits = 0;
        var snapshots = new string?[][]
        {
            [@"C:\Raven\Raven.exe", @"C:\Raven\Raven.exe", @"C:\other\Raven.exe"],
            [@"C:\Raven\Raven.exe"],
            [@"C:\other\Raven.exe"],
        };
        Assert.True(Raven.Updater.UpdaterRuntime.WaitForRavenExit(@"C:\Raven", TimeSpan.FromSeconds(5), () => snapshots[calls++], () => waits++));
        Assert.Equal(3, calls);
        Assert.Equal(2, waits);
        Assert.False(Raven.Updater.UpdaterRuntime.WaitForRavenExit(@"C:\Raven", TimeSpan.Zero, () => [null], () => { }));
        Assert.False(Raven.Updater.UpdaterRuntime.WaitForRavenExit(@"C:\Raven", TimeSpan.Zero, () => [@"c:\raven\Raven.exe"], () => { }));
    }

    private static string Owned(string root)
    {
        var path = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, SelfUpdateFiles.WorkspaceMarker), "Raven self-update staging v1");
        return path;
    }
}
