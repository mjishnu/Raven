using Raven.Updater;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Security.Cryptography;
using FileUpdater = Raven.Updater.Updater;

namespace Raven.Tests.Updates;

public sealed class UpdaterTests
{
    [Fact]
    public void VerifiedArchive_DeterminesInstalledBytes_WhenExtractedStagingChanges()
    {
        using var fixture = new UpdateFixture();
        var digest = WriteReleaseArchive(fixture.Options);
        File.WriteAllText(Path.Combine(fixture.Options.SourceDirectory, "Raven.exe"), "changed staging");

        new FileUpdater(fixture.Options with { Digest = digest }, new FakeRuntime { UseArchive = true }, _ => { }).Run();

        Assert.Equal("new", File.ReadAllText(fixture.Exe));
    }

    [Fact]
    public void ChangedArchive_IsRejectedBeforeInstallationChanges()
    {
        using var fixture = new UpdateFixture();
        var digest = WriteReleaseArchive(fixture.Options);
        File.AppendAllText(fixture.Options.ArchivePath, "changed archive");

        Assert.Throws<InvalidDataException>(() => new FileUpdater(fixture.Options with { Digest = digest },
            new FakeRuntime { UseArchive = true }, _ => { }).Run());

        Assert.Equal("old", File.ReadAllText(fixture.Exe));
    }

    [Fact]
    public void Rollback_UsesInstallOwnedReceipt_AfterTemporaryPayloadDisappears()
    {
        using var fixture = new UpdateFixture();
        var runtime = new FakeRuntime();
        new FileUpdater(fixture.Options with { CopyOnly = true }, runtime, _ => { }).Run();
        foreach (var file in Directory.GetFiles(fixture.Options.SourceDirectory)) File.Delete(file);
        Directory.Delete(fixture.Options.SourceDirectory);
        File.Delete(Path.Combine(fixture.Options.WorkspaceDirectory, SelfUpdateFiles.WorkspaceMarker));

        new FileUpdater(fixture.Options with { CopyOnly = true, RollbackOnly = true }, runtime, _ => { }).Run();

        Assert.Equal("old", File.ReadAllText(fixture.Exe));
    }

    [Fact]
    public void Payload_CannotReplaceRecoveryTransactions()
    {
        using var fixture = new UpdateFixture();
        var reserved = Path.Combine(fixture.Options.SourceDirectory, SelfUpdateFiles.TransactionsFolder);
        Directory.CreateDirectory(reserved);
        File.WriteAllText(Path.Combine(reserved, "injected.txt"), "unexpected");

        Assert.Throws<InvalidDataException>(() => new FileUpdater(fixture.Options, new FakeRuntime(), _ => { }).Run());
        Assert.Equal("old", File.ReadAllText(fixture.Exe));
    }

    [Fact]
    public void InvalidPrivilegedTarget_CannotWriteCallerFailurePathOrRelaunch()
    {
        using var fixture = new UpdateFixture();
        var runtime = new FakeRuntime { IsPrivileged = true, TargetError = new InvalidDataException("foreign target") };

        Assert.Throws<InvalidDataException>(() => new FileUpdater(fixture.Options, runtime, _ => { }).Run());

        Assert.False(File.Exists(fixture.Options.FailureMarkerPath));
        Assert.Equal(0, runtime.Relaunches);
    }

    [Fact]
    public void InstalledHelper_CannotTargetAnotherDirectory()
    {
        using var fixture = new UpdateFixture();
        UpdaterRuntime.ValidateTarget(fixture.Options, fixture.Options.TargetDirectory + Path.DirectorySeparatorChar);
        Assert.Throws<InvalidDataException>(() => UpdaterRuntime.ValidateTarget(fixture.Options, fixture.Options.WorkspaceDirectory));
    }

    [Fact]
    public void InterruptedReplacement_RetainedInstalledHelperCanRecoverItsOwnTransaction()
    {
        using var fixture = new UpdateFixture();
        PrepareInterruptedReplacement(fixture, phase: 1);
        var backup = Path.Combine(fixture.Options.TransactionDirectory, "backup");

        UpdaterRuntime.ValidateTarget(fixture.Options with { CopyOnly = true, RollbackOnly = true }, backup);

        Assert.Throws<InvalidDataException>(() => UpdaterRuntime.ValidateTarget(fixture.Options, backup));
        Assert.Throws<InvalidDataException>(() => UpdaterRuntime.ValidateTarget(
            fixture.Options with { CopyOnly = true, RollbackOnly = true }, fixture.Options.SourceDirectory));
        Assert.Throws<InvalidDataException>(() => UpdaterRuntime.ValidateTarget(
            fixture.Options with { CopyOnly = true, RollbackOnly = true,
                WorkspaceDirectory = Path.Combine(Path.GetDirectoryName(fixture.Options.WorkspaceDirectory)!, Guid.NewGuid().ToString("N")) }, backup));
    }

    [Theory]
    [InlineData("ownership")]
    [InlineData("recovery")]
    [InlineData("added-files")]
    public void InterruptedReplacement_RetainedHelperRejectsUnownedTransaction(string missing)
    {
        using var fixture = new UpdateFixture();
        PrepareInterruptedReplacement(fixture, phase: 1);
        File.Delete(Path.Combine(fixture.Options.TransactionDirectory, missing switch
        {
            "ownership" => SelfUpdateFiles.WorkspaceMarker,
            "added-files" => "added-files.txt",
            _ => "recovery-required",
        }));

        Assert.Throws<InvalidDataException>(() => UpdaterRuntime.ValidateTarget(
            fixture.Options with { CopyOnly = true, RollbackOnly = true }, Path.Combine(fixture.Options.TransactionDirectory, "backup")));
    }

    [Fact]
    public void InterruptedReplacement_RetainedHelperRejectsBackupJunction()
    {
        using var fixture = new UpdateFixture();
        PrepareInterruptedReplacement(fixture, phase: 1);
        var backup = Path.Combine(fixture.Options.TransactionDirectory, "backup");
        Directory.Move(backup, fixture.Options.SourceDirectory);
        fixture.Junction(Path.Combine("target", SelfUpdateFiles.TransactionsFolder,
            Path.GetFileName(fixture.Options.TransactionDirectory), "backup"), fixture.Options.SourceDirectory);

        Assert.Throws<InvalidDataException>(() => UpdaterRuntime.ValidateTarget(
            fixture.Options with { CopyOnly = true, RollbackOnly = true }, backup));
    }

    [Fact]
    public void InterruptedReplacement_RejectsEscapingRecoveryJournalBeforeChangingFiles()
    {
        using var fixture = new UpdateFixture();
        PrepareInterruptedReplacement(fixture, phase: 2);
        var journal = Path.Combine(fixture.Options.TransactionDirectory, "added-files.txt");
        File.WriteAllLines(journal, File.ReadAllLines(journal).Append("../personal.txt"));

        Assert.Throws<InvalidDataException>(() => new FileUpdater(fixture.Options with { CopyOnly = true, RollbackOnly = true },
            new FakeRuntime { UseArchive = true }, _ => { }).Run());

        Assert.Equal("new", File.ReadAllText(fixture.Exe));
        Assert.Equal("personal", File.ReadAllText(Path.Combine(fixture.Options.TargetDirectory, "personal.txt")));
    }

    [Fact]
    public void Relaunch_WaitsForTheUpdaterToReleaseMaintenance()
    {
        using var fixture = new UpdateFixture();
        var start = UpdaterRuntime.CreateRelaunchStartInfo(fixture.Options, 54321);
        Assert.Equal(fixture.Exe, start.FileName);
        Assert.Equal(["--wait-for-pid", "54321"], start.ArgumentList);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivilegedDigest_IsAuthenticatedAgainstFixedOfficialEndpoint(bool matches)
    {
        var digest = "sha256:" + new string('a', 64);
        using var client = new HttpClient(new DigestHandler(digest, matches));
        Assert.Equal(matches, await UpdaterRuntime.IsOfficialDigestAsync(client, digest));
    }

    [Fact]
    public async Task PrivilegedVerification_UsesTheTransferredAuthenticatedProxy()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxy = new SelfUpdateProxy(true, $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}",
            "dummy-user", "dummy-password");
        using var handoff = new SelfUpdateProxyHandoff(proxy);
        var sending = handoff.SendAsync(Environment.ProcessId, token);
        var received = await SelfUpdateProxyHandoff.ReceiveAsync(handoff.PipeName, token);
        await sending;
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(token);
            using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
            var initial = await ReadProxyHeaderAsync(reader, token);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"regression\"\r\nContent-Length: 0\r\n\r\n"), token);
            var authenticated = await ReadProxyHeaderAsync(reader, token);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), token);
            return (initial, authenticated);
        }, CancellationToken.None);
        using var client = UpdaterRuntime.CreateVerificationClient(received);
        client.Timeout = TimeSpan.FromSeconds(5);
        try
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => UpdaterRuntime.IsOfficialDigestAsync(client,
                "sha256:" + new string('a', 64)));
            var (initial, authenticated) = await server.WaitAsync(token);
            Assert.StartsWith("CONNECT api.github.com:443 HTTP/1.1", initial);
            Assert.DoesNotContain("Proxy-Authorization:", initial, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Proxy-Authorization: Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("dummy-user:dummy-password")),
                authenticated, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await timeout.CancelAsync();
            listener.Stop();
            try { await server; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    private static async Task<string> ReadProxyHeaderAsync(StreamReader reader, CancellationToken token)
    {
        var lines = new List<string>();
        while (await reader.ReadLineAsync(token) is { } line && line.Length > 0)
            lines.Add(line);
        return string.Join("\n", lines);
    }

    [Fact]
    public void ProxyHandoffArguments_RoundTripOpaquePipeName()
    {
        var options = new UpdateOptions(42, @"C:\staging\extract", @"C:\app", @"C:\app\Raven.exe",
            @"C:\staging", @"C:\staging\failure.txt", Digest: "sha256:" + new string('a', 64));
        var pipe = $"Raven.UpdateProxy.{Environment.ProcessId}.{Guid.NewGuid():N}";
        var arguments = options.Arguments().Concat(["--proxy-pipe", pipe]).ToArray();

        Assert.True(UpdateOptions.TryParse(arguments, out var parsed));
        Assert.Contains(pipe, parsed!.Arguments());
    }

    [Fact]
    public void ProxyHandoffArguments_RejectDuplicatePipeOption()
    {
        var options = new UpdateOptions(42, @"C:\staging\extract", @"C:\app", @"C:\app\Raven.exe",
            @"C:\staging", @"C:\staging\failure.txt", Digest: "sha256:" + new string('a', 64));
        var pipe = $"Raven.UpdateProxy.{Environment.ProcessId}.{Guid.NewGuid():N}";

        Assert.False(UpdateOptions.TryParse(options.Arguments().Concat(["--proxy-pipe", pipe, "--proxy-pipe", pipe]).ToArray(), out _));
    }

    [Fact]
    public void Arguments_RequireVerifiedReleaseDigest()
    {
        var options = new UpdateOptions(42, @"C:\staging\extract", @"C:\app", @"C:\app\Raven.exe",
            @"C:\staging", @"C:\staging\failure.txt");
        Assert.False(UpdateOptions.TryParse(options.Arguments().ToArray(), out _));
    }

    [Fact]
    public void RecoveryArguments_DoNotRequireDownloadedReleaseDigest()
    {
        var options = new UpdateOptions(42, @"C:\staging\extract", @"C:\app", @"C:\app\Raven.exe",
            @"C:\staging", @"C:\staging\failure.txt", RollbackOnly: true);

        Assert.True(UpdateOptions.TryParse(options.Arguments().Append("--copy-only").ToArray(), out var parsed));
        Assert.Null(parsed!.Digest);
        Assert.True(parsed.CopyOnly);
        Assert.True(parsed.RollbackOnly);
    }

    [Fact]
    public void CopyOnlyReplacement_StillRequiresVerifiedReleaseDigest()
    {
        var options = new UpdateOptions(42, @"C:\staging\extract", @"C:\app", @"C:\app\Raven.exe",
            @"C:\staging", @"C:\staging\failure.txt");

        Assert.False(UpdateOptions.TryParse(options.Arguments().Append("--copy-only").ToArray(), out _));
    }

    [Fact]
    public void Arguments_PreserveVerifiedReleaseDigest()
    {
        var options = new UpdateOptions(42, @"C:\staging\extract", @"C:\app", @"C:\app\Raven.exe",
            @"C:\staging", @"C:\staging\failure.txt", Digest: "sha256:" + new string('a', 64));
        Assert.True(UpdateOptions.TryParse(options.Arguments().ToArray(), out var parsed));
        Assert.Equal(options.Digest, parsed!.Digest);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replacement_HasRecoveryMarker_AndRollbackClearsItOnlyWhenComplete(bool blockRollback)
    {
        using var fixture = new UpdateFixture();
        var marker = Path.Combine(fixture.Options.TransactionDirectory, "recovery-required");
        FileStream? lockedIncoming = null;
        FileStream? lockedBackup = null;
        var protectedDuringCopy = false;
        try
        {
            var updater = new FileUpdater(fixture.Options, new FakeRuntime(), message =>
            {
                if (message != "Replacing update file: Raven.exe") return;
                var backup = Path.Combine(fixture.Options.TransactionDirectory, "backup", "Raven.exe");
                protectedDuringCopy = File.Exists(marker) && File.ReadAllText(backup) == "old";
                lockedIncoming = new FileStream(Path.Combine(fixture.Options.TransactionDirectory, "incoming", "Raven.exe"),
                    FileMode.Open, FileAccess.Read, FileShare.Read);
                if (blockRollback)
                    lockedBackup = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.None);
            });
            Assert.ThrowsAny<IOException>(updater.Run);
            Assert.True(protectedDuringCopy);
            Assert.Equal(blockRollback, File.Exists(marker));
        }
        finally { lockedIncoming?.Dispose(); lockedBackup?.Dispose(); }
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
        Assert.False(File.Exists(Path.Combine(fixture.Options.TransactionDirectory, "recovery-required")));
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
            @"C:\staging path", @"C:\staging path\failure.txt", RollbackOnly: true, Digest: "sha256:" + new string('a', 64));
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

    [Theory]
    [InlineData(0)] // Only some originals reached backup; nothing new is published.
    [InlineData(1)] // A newly added file is published, but Raven.exe is still absent.
    [InlineData(2)] // All new files are published, but the completion receipt is absent.
    public void InterruptedReplacement_RestoresOriginalsWithoutDownloadedPayload(int phase)
    {
        using var fixture = new UpdateFixture();
        PrepareInterruptedReplacement(fixture, phase);

        new FileUpdater(fixture.Options with { CopyOnly = true, RollbackOnly = true },
            new FakeRuntime { UseArchive = true }, _ => { }).Run();

        Assert.Equal("old", File.ReadAllText(fixture.Exe));
        Assert.Equal("old dependency", File.ReadAllText(Path.Combine(fixture.Options.TargetDirectory, "dependency.dll")));
        Assert.Equal("old orphan", File.ReadAllText(Path.Combine(fixture.Options.TargetDirectory, "dropped.dll")));
        Assert.Equal("personal", File.ReadAllText(Path.Combine(fixture.Options.TargetDirectory, "personal.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Options.TargetDirectory, "added.dll")));
        Assert.False(File.Exists(Path.Combine(fixture.Options.TransactionDirectory, "recovery-required")));
    }

    [Fact]
    public void InterruptedReplacement_FailedRecoveryRetainsOriginalsForIdempotentRetry()
    {
        using var fixture = new UpdateFixture();
        PrepareInterruptedReplacement(fixture, phase: 2);
        var backup = Path.Combine(fixture.Options.TransactionDirectory, "backup");
        var recovery = fixture.Options with { CopyOnly = true, RollbackOnly = true };
        using (var locked = new FileStream(Path.Combine(backup, "dependency.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => new FileUpdater(recovery, new FakeRuntime { UseArchive = true }, _ => { }).Run());
            Assert.Equal("old", File.ReadAllText(fixture.Exe));
            Assert.Equal("new dependency", File.ReadAllText(Path.Combine(fixture.Options.TargetDirectory, "dependency.dll")));
            Assert.True(File.Exists(Path.Combine(fixture.Options.TransactionDirectory, "recovery-required")));
            Assert.Equal("old", File.ReadAllText(Path.Combine(backup, "Raven.exe")));
        }

        // A terminated or partially failed rollback must not consume the only original copies.
        new FileUpdater(recovery, new FakeRuntime { UseArchive = true }, _ => { }).Run();
        new FileUpdater(recovery, new FakeRuntime { UseArchive = true }, _ => { }).Run();

        Assert.Equal("old", File.ReadAllText(fixture.Exe));
        Assert.Equal("old dependency", File.ReadAllText(Path.Combine(fixture.Options.TargetDirectory, "dependency.dll")));
        Assert.Equal("old orphan", File.ReadAllText(Path.Combine(fixture.Options.TargetDirectory, "dropped.dll")));
        Assert.False(File.Exists(Path.Combine(fixture.Options.TargetDirectory, "added.dll")));
        Assert.False(File.Exists(Path.Combine(fixture.Options.TransactionDirectory, "recovery-required")));
        Assert.Equal("old dependency", File.ReadAllText(Path.Combine(backup, "dependency.dll")));
    }

    [Theory]
    [InlineData("ownership")]
    [InlineData("added-files")]
    [InlineData("recovery")]
    public void InterruptedReplacement_RejectsIncompleteRecoveryReceipts(string missing)
    {
        using var fixture = new UpdateFixture();
        PrepareInterruptedReplacement(fixture, phase: 2);
        var path = missing switch
        {
            "ownership" => SelfUpdateFiles.WorkspaceMarker,
            "added-files" => "added-files.txt",
            _ => "recovery-required",
        };
        File.Delete(Path.Combine(fixture.Options.TransactionDirectory, path));

        Assert.Throws<InvalidDataException>(() => new FileUpdater(fixture.Options with { CopyOnly = true, RollbackOnly = true },
            new FakeRuntime { UseArchive = true }, _ => { }).Run());

        Assert.Equal("new", File.ReadAllText(fixture.Exe));
        Assert.Equal("new dependency", File.ReadAllText(Path.Combine(fixture.Options.TargetDirectory, "dependency.dll")));
    }

    private static void PrepareInterruptedReplacement(UpdateFixture fixture, int phase)
    {
        var target = fixture.Options.TargetDirectory;
        File.WriteAllText(Path.Combine(target, "Raven.Updater.exe"), "old updater");
        File.WriteAllText(Path.Combine(target, "dependency.dll"), "old dependency");
        File.WriteAllText(Path.Combine(target, "dropped.dll"), "old orphan");
        File.WriteAllText(Path.Combine(target, "personal.txt"), "personal");
        File.WriteAllLines(Path.Combine(target, SelfUpdateFiles.ManifestName), ["Raven.exe", "Raven.Updater.exe", "dependency.dll", "dropped.dll"]);
        File.WriteAllText(Path.Combine(fixture.Options.SourceDirectory, "dependency.dll"), "new dependency");
        File.WriteAllText(Path.Combine(fixture.Options.SourceDirectory, "added.dll"), "new addition");
        new FileUpdater(fixture.Options with { CopyOnly = true }, new FakeRuntime(), _ => { }).Run();

        // Retain receipts produced by the real replacement. Rewind publication to the filesystem
        // state at each crash boundary, rather than letting an exception run synchronous rollback.
        var transaction = fixture.Options.TransactionDirectory;
        File.Delete(Path.Combine(transaction, "replacement-completed"));
        File.Delete(Path.Combine(transaction, "completed"));
        File.WriteAllText(Path.Combine(transaction, "recovery-required"), Path.Combine(transaction, "backup"));
        if (phase < 2)
        {
            foreach (var relative in new[] { "Raven.exe", "Raven.Updater.exe", "dependency.dll", "added.dll", SelfUpdateFiles.ManifestName })
            {
                if (phase == 1 && relative == "added.dll") continue;
                File.Move(Path.Combine(target, relative), Path.Combine(transaction, "incoming", relative));
            }
        }
        if (phase == 0)
            File.Move(Path.Combine(transaction, "backup", "dependency.dll"), Path.Combine(target, "dependency.dll"));

        // A recovery transaction must work after TEMP cleanup and without a release/network lookup.
        Directory.Delete(fixture.Options.SourceDirectory, recursive: true);
        File.Delete(Path.Combine(fixture.Options.WorkspaceDirectory, SelfUpdateFiles.WorkspaceMarker));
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
        Assert.False(File.Exists(Path.Combine(fixture.Options.TransactionDirectory, "recovery-required")));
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
        public string Junction(string name, string target) => _fixture.Junction(name, target);
        public void Dispose() => _fixture.Dispose();
    }

    private sealed class FakeRuntime : IUpdaterRuntime
    {
        public bool IsPrivileged { get; init; }
        public bool UseArchive { get; init; }
        public Exception? TargetError { get; init; }
        public void ValidateTarget(UpdateOptions options) { if (TargetError is not null) throw TargetError; }
        public IDisposable OpenMaintenanceSignal() => new Lease(() => { });
        public IUpdatePayload OpenPayload(UpdateOptions options) => UseArchive
            ? ZipUpdatePayload.Open(options.ArchivePath, options.Digest!, new SelfUpdateFiles())
            : new DirectoryPayload(options.SourceDirectory);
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

    private sealed class DirectoryPayload(string root) : IUpdatePayload
    {
        public IReadOnlyList<string> Files => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path)).ToArray();
        public Stream OpenRead(string relative) => File.OpenRead(Path.Combine(root, relative));
        public void Dispose() { }
    }

    private static string WriteReleaseArchive(UpdateOptions options)
    {
        using (var zip = ZipFile.Open(options.ArchivePath, ZipArchiveMode.Create))
            foreach (var file in Directory.GetFiles(options.SourceDirectory))
                zip.CreateEntryFromFile(file, Path.GetFileName(file));
        return "sha256:" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(options.ArchivePath)));
    }

    private sealed class DigestHandler(string digest, bool matches) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://api.github.com/repos/mjishnu/raven/releases/latest", request.RequestUri!.AbsoluteUri);
            Assert.Contains("Raven-Updater", request.Headers.UserAgent.ToString(), StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"assets":[{"digest":"{{(matches ? digest : "sha256:" + new string('b', 64))}}"}]}"""),
            });
        }
    }
}
