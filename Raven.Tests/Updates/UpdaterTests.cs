using Raven.Updater;
using FileUpdater = Raven.Updater.Updater;

namespace Raven.Tests.Updates;

public sealed class UpdaterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replacement_HasRecoveryMarker_AndRollbackClearsItOnlyWhenComplete(bool blockRollback)
    {
        using var fixture = new UpdateFixture();
        var marker = Path.Combine(fixture.Options.WorkspaceDirectory, "recovery-required");
        using var lockedSource = new FileStream(Path.Combine(fixture.Options.SourceDirectory, "Raven.Updater.exe"),
            FileMode.Open, FileAccess.Read, FileShare.None);
        FileStream? lockedTarget = null;
        var protectedDuringCopy = false;
        try
        {
            var updater = new FileUpdater(fixture.Options, new FakeRuntime(), message =>
            {
                if (!message.StartsWith("Copy attempt", StringComparison.Ordinal)) return;
                protectedDuringCopy |= File.Exists(marker) && File.ReadAllText(fixture.Exe) == "new";
                if (blockRollback && lockedTarget is null)
                    lockedTarget = new FileStream(fixture.Exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            });
            Assert.ThrowsAny<IOException>(updater.Run);
            Assert.True(protectedDuringCopy);
            Assert.Equal(blockRollback, File.Exists(marker));
        }
        finally { lockedTarget?.Dispose(); }
    }

    [Fact]
    public void InvalidLocations_WriteFailureMarker_AndTryOriginalRelaunch()
    {
        using var fixture = new UpdateFixture();
        var runtime = new FakeRuntime();
        Assert.Throws<InvalidDataException>(() => new FileUpdater(fixture.Options with { ExecutablePath = Path.Combine(fixture.Options.TargetDirectory, "Renamed.exe") }, runtime, _ => { }).Run());
        Assert.True(File.Exists(fixture.Options.FailureMarkerPath));
        Assert.Equal(1, runtime.Relaunches);
        Assert.Equal("old", File.ReadAllText(fixture.Exe));
    }

    [Fact]
    public void CompletionMarkerFailure_StillRelaunchesRaven()
    {
        using var fixture = new UpdateFixture();
        Directory.CreateDirectory(Path.Combine(fixture.Options.WorkspaceDirectory, "completed"));
        var runtime = new FakeRuntime();
        new FileUpdater(fixture.Options, runtime, _ => { }).Run();
        Assert.Equal(1, runtime.Relaunches);
    }

    [Fact]
    public void RelaunchFailure_IsReportedAsFailure()
    {
        using var fixture = new UpdateFixture();
        var error = new IOException("launch failed");
        var runtime = new FakeRuntime { RelaunchError = error };
        Assert.Same(error, Assert.Throws<IOException>(() => new FileUpdater(fixture.Options, runtime, _ => { }).Run()));
        Assert.True(File.Exists(fixture.Options.FailureMarkerPath));
        Assert.True(runtime.LockDisposed);
        Assert.Equal("old", File.ReadAllText(fixture.Exe));
    }

    [Fact]
    public void NewVersionLaunchFailure_RestoresAndRelaunchesOldVersion()
    {
        using var fixture = new UpdateFixture();
        var runtime = new FakeRuntime { RelaunchError = new IOException("new binary could not start"), FailedRelaunches = 1 };
        Assert.Throws<IOException>(() => new FileUpdater(fixture.Options, runtime, _ => { }).Run());
        Assert.Equal("old", File.ReadAllText(fixture.Exe));
        Assert.Equal(2, runtime.Relaunches);
        Assert.True(File.Exists(fixture.Options.FailureMarkerPath));
        Assert.False(File.Exists(Path.Combine(fixture.Options.WorkspaceDirectory, "recovery-required")));
    }

    [Fact]
    public void RelaunchFailure_DoesNotHideTheOriginalFailure()
    {
        using var fixture = new UpdateFixture();
        var runtime = new FakeRuntime { Exited = false, RelaunchError = new IOException("launch failed too") };
        Assert.Throws<TimeoutException>(() => new FileUpdater(fixture.Options, runtime, _ => { }).Run());
        Assert.Contains("Raven is still running", File.ReadAllText(fixture.Options.FailureMarkerPath), StringComparison.Ordinal);
    }

    [Fact]
    public void RecoveryArguments_RequireCopyOnly_AndPreservePaths()
    {
        var options = new UpdateOptions(42, @"C:\staging path\extract", @"C:\install path", @"C:\install path\Raven.exe",
            @"C:\staging path", @"C:\staging path\failure.txt", RollbackOnly: true);
        Assert.False(UpdateOptions.TryParse(options.Arguments().ToArray(), out _));
        Assert.True(UpdateOptions.TryParse(options.Arguments().Append("--copy-only").ToArray(), out var parsed));
        Assert.True(parsed!.CopyOnly);
        Assert.True(parsed.RollbackOnly);
        Assert.Equal(options.SourceDirectory, parsed.SourceDirectory);
    }

    [Fact]
    public void CopyOnlyRollback_RestoresACompletedTransaction_WithoutLaunching()
    {
        using var fixture = new UpdateFixture();
        var runtime = new FakeRuntime();
        new FileUpdater(fixture.Options with { CopyOnly = true }, runtime, _ => { }).Run();
        Assert.Equal("new", File.ReadAllText(fixture.Exe));
        new FileUpdater(fixture.Options with { CopyOnly = true, RollbackOnly = true }, runtime, _ => { }).Run();
        Assert.Equal("old", File.ReadAllText(fixture.Exe));
        Assert.Equal(0, runtime.Relaunches);
    }

    [Fact]
    public void Timeout_LeavesOldFiles_ReportsFailure_AndRelaunches()
    {
        using var fixture = new UpdateFixture();
        var runtime = new FakeRuntime { Exited = false };
        Assert.Throws<TimeoutException>(() => new FileUpdater(fixture.Options, runtime, _ => { }).Run());
        Assert.Equal("old", File.ReadAllText(fixture.Exe));
        Assert.True(File.Exists(fixture.Options.FailureMarkerPath));
        Assert.Equal(1, runtime.Relaunches);
        Assert.True(runtime.LockDisposed);
    }

    [Fact]
    public void SuccessfulReplacement_RemovesOnlyManifestOrphans_AndRelaunchesUnderInterlock()
    {
        using var fixture = new UpdateFixture();
        File.WriteAllLines(Path.Combine(fixture.Options.TargetDirectory, SelfUpdateFiles.ManifestName), ["Raven.exe", "dropped.dll"]);
        File.WriteAllText(Path.Combine(fixture.Options.TargetDirectory, "dropped.dll"), "old owned file");
        File.WriteAllText(Path.Combine(fixture.Options.TargetDirectory, "personal.txt"), "keep");
        var runtime = new FakeRuntime();
        new FileUpdater(fixture.Options, runtime, _ => { }).Run();
        Assert.Equal("new", File.ReadAllText(fixture.Exe));
        Assert.False(File.Exists(Path.Combine(fixture.Options.WorkspaceDirectory, "recovery-required")));
        Assert.False(File.Exists(Path.Combine(fixture.Options.TargetDirectory, "dropped.dll")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(fixture.Options.TargetDirectory, "personal.txt")));
        Assert.Equal(1, runtime.Relaunches);
        Assert.True(runtime.WaitedWhileLocked);
        Assert.False(File.Exists(fixture.Options.FailureMarkerPath));
    }

    [Fact]
    public void CopyFailure_RestoresOldExecutable_AndPreservesTheOriginalError()
    {
        using var fixture = new UpdateFixture();
        var collision = Path.Combine(fixture.Options.TargetDirectory, "z.dll");
        using var locked = new FileStream(collision, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        File.WriteAllText(Path.Combine(fixture.Options.SourceDirectory, "z.dll"), "new dll");
        var runtime = new FakeRuntime();
        Assert.ThrowsAny<IOException>(() => new FileUpdater(fixture.Options, runtime, _ => { }).Run());
        Assert.Equal("old", File.ReadAllText(fixture.Exe));
        Assert.Equal(1, runtime.Relaunches);
        Assert.True(File.Exists(fixture.Options.FailureMarkerPath));
    }

    [Fact]
    public void ProtectedInstall_UsesCopyOnlyChild_AndParentRelaunches()
    {
        using var fixture = new UpdateFixture();
        var runtime = new FakeRuntime { Writable = false };
        new FileUpdater(fixture.Options, runtime, _ => { }).Run();
        Assert.Equal(1, runtime.Elevations);
        Assert.Equal(1, runtime.Relaunches);
        Assert.Equal("old", File.ReadAllText(fixture.Exe)); // The fake never performs a real elevation.
    }

    [Fact]
    public void ElevatedChildFailure_ReportsFailure_AndParentRelaunchesOldVersion()
    {
        using var fixture = new UpdateFixture();
        var runtime = new FakeRuntime { Writable = false, ElevatedExitCode = 1 };
        Assert.Throws<IOException>(() => new FileUpdater(fixture.Options, runtime, _ => { }).Run());
        Assert.Equal("old", File.ReadAllText(fixture.Exe));
        Assert.Equal(1, runtime.Relaunches);
        Assert.True(File.Exists(fixture.Options.FailureMarkerPath));
    }

    [Fact]
    public void CopyOnlyChild_DoesNoLaunchElevationOrProcessCoordination()
    {
        using var fixture = new UpdateFixture();
        var runtime = new FakeRuntime();
        new FileUpdater(fixture.Options with { CopyOnly = true }, runtime, _ => { }).Run();
        Assert.Equal("new", File.ReadAllText(fixture.Exe));
        Assert.Equal(0, runtime.Relaunches);
        Assert.Equal(0, runtime.Elevations);
        Assert.False(runtime.WaitedWhileLocked);
    }

    [Theory]
    [InlineData("../personal.txt")]
    [InlineData("C:\\outside.dll")]
    [InlineData("Raven.exe:stream")]
    public void UnsafePriorManifest_AbortsBeforeChangingFiles(string entry)
    {
        using var fixture = new UpdateFixture();
        File.WriteAllLines(Path.Combine(fixture.Options.TargetDirectory, SelfUpdateFiles.ManifestName), [entry]);
        Assert.Throws<InvalidDataException>(() => new FileUpdater(fixture.Options, new FakeRuntime(), _ => { }).Run());
        Assert.Equal("old", File.ReadAllText(fixture.Exe));
    }

    [Fact]
    public void Rollback_ContinuesAfterOneRestoreFails()
    {
        using var fixture = new SelfUpdateFixture();
        var backupA = Path.Combine(fixture.Root, "backup-a");
        var backupB = Path.Combine(fixture.Root, "backup-b");
        File.WriteAllText(backupB, "restored");
        var targetB = Path.Combine(fixture.Root, "b");
        var logs = new List<string>();
        Assert.False(FileUpdater.RollBack([], [(Path.Combine(fixture.Root, "a"), backupA), (targetB, backupB)], logs.Add));
        Assert.Equal("restored", File.ReadAllText(targetB));
        Assert.Single(logs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CopyOnlyChecksProcessesBeforeCopyOrRollback(bool rollback)
    {
        using var fixture = new UpdateFixture();
        var runtime = new FakeRuntime { Exited = false };
        Assert.Throws<TimeoutException>(() => new FileUpdater(fixture.Options with
            { CopyOnly = true, RollbackOnly = rollback }, runtime, _ => { }).Run());
        Assert.Equal("old", File.ReadAllText(fixture.Exe));
        Assert.Equal(0, runtime.Relaunches);
    }

    [Theory]
    [InlineData(@"C:\", @"C:\Raven.exe", false)]
    [InlineData(@"C:\Apps\Raven\", @"C:\Apps\Raven\Raven.exe", false)]
    [InlineData(@"C:\Apps\Raven", @"C:\Apps\RavenOther\Raven.exe", true)]
    public void ProcessMatchingHonorsDirectoryBoundaries(string target, string path, bool exited)
    {
        Assert.Equal(exited, UpdaterRuntime.WaitForRavenExit(target, TimeSpan.Zero, () => [path], () => { }));
    }

    private sealed class UpdateFixture : IDisposable
    {
        private readonly SelfUpdateFixture _fixture = new();
        public UpdateOptions Options { get; }
        public string Exe => Options.ExecutablePath;
        public UpdateFixture()
        {
            var workspace = _fixture.DirectoryPath(Guid.NewGuid().ToString("N"));
            var source = _fixture.DirectoryPath(Path.Combine(workspace, "extract"));
            var target = _fixture.DirectoryPath("target");
            File.WriteAllText(Path.Combine(workspace, SelfUpdateFiles.WorkspaceMarker), "owned");
            File.WriteAllText(Path.Combine(workspace, "lease"), string.Empty);
            Options = new(123, source, target, Path.Combine(target, "Raven.exe"), workspace, Path.Combine(_fixture.Root, "failure.txt"));
            File.WriteAllText(Exe, "old");
            File.WriteAllText(Path.Combine(source, "Raven.exe"), "new");
            File.WriteAllText(Path.Combine(source, "Raven.Updater.exe"), "new updater");
        }
        public void Dispose() => _fixture.Dispose();
    }

    private sealed class FakeRuntime : IUpdaterRuntime
    {
        public bool Exited { get; init; } = true;
        public bool Writable { get; init; } = true;
        public int ElevatedExitCode { get; init; }
        public Exception? RelaunchError { get; init; }
        public int FailedRelaunches { get; init; } = int.MaxValue;
        public int Elevations { get; private set; }
        public int Relaunches { get; private set; }
        public bool LockDisposed { get; private set; }
        public bool WaitedWhileLocked { get; private set; }
        private bool _locked;
        public IDisposable AcquireInterlock() { _locked = true; return new Lease(() => { LockDisposed = true; _locked = false; }); }
        public bool WaitForRavenExit(UpdateOptions options, TimeSpan timeout) { WaitedWhileLocked = _locked; return Exited; }
        public bool IsTargetWritable(string directory) => Writable;
        public int RunElevatedCopy(UpdateOptions options) { Elevations++; return ElevatedExitCode; }
        public void Relaunch(UpdateOptions options) { Relaunches++; if (RelaunchError is not null && Relaunches <= FailedRelaunches) throw RelaunchError; }
        private sealed class Lease(Action dispose) : IDisposable { public void Dispose() => dispose(); }
    }
}
