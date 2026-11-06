using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Raven.Tests.Jobs;

namespace Raven.Tests.Downloads;

public sealed class ReliabilityTransferTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("raven-transfer-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task DisposedAttemptTimerCannotPublishLateStall()
    {
        using var server = new LocalHttpServer { Respond = _ => (200, Encoding.UTF8.GetBytes("payload")) };
        var time = new LateTimerTime();
        var reporter = new RecordingReporter();
        var fetcher = new FileFetcher(Options.Create(new PackageDownloaderOptions { MaxRetriesPerFile = 1 }),
            NullLogger<FileFetcher>.Instance, time);
        var file = new PlannedFile(new("app.msix", server.Url("pkg"), []), Path.Combine(_root, "app.msix"),
            true, null, PlannedAction.Full, null, _root);
        var result = await fetcher.FetchAsync(file, "product", reporter, TestContext.Current.CancellationToken);
        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        time.FireDisposedCallback();
        Assert.DoesNotContain("Stalled", reporter.Calls);
    }

    [Fact]
    public async Task DisposedAttemptTimerCannotPublishStallDuringRetryBackoff()
    {
        var requests = 0;
        using var server = new LocalHttpServer { Respond = _ =>
            Interlocked.Increment(ref requests) == 1 ? (503, []) : (200, Encoding.UTF8.GetBytes("payload")) };
        var time = new LateTimerTime();
        var reporter = new RecordingReporter();
        var fetcher = new FileFetcher(Options.Create(new PackageDownloaderOptions { MaxRetriesPerFile = 2 }),
            NullLogger<FileFetcher>.Instance, time);
        var file = new PlannedFile(new("app.msix", server.Url("pkg"), []), Path.Combine(_root, "app.msix"),
            true, null, PlannedAction.Full, null, _root);
        var fetch = fetcher.FetchAsync(file, "product", reporter, TestContext.Current.CancellationToken);
        await time.BackoffCreated.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        time.FireDisposedCallback();
        time.ReleaseBackoff();
        Assert.Equal(PackageDownloadOutcome.Completed, (await fetch).Outcome);
        Assert.Equal([2], reporter.RetryAttempts);
        Assert.DoesNotContain("Stalled", reporter.Calls);
    }

    private sealed class LateTimerTime : TimeProvider
    {
        private long _timestamp;
        private readonly List<(TimerCallback Callback, object? State)> _callbacks = [];
        public TaskCompletionSource BackoffCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _timestamp;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callbacks.Add((callback, state));
            if (_callbacks.Count == 2) BackoffCreated.TrySetResult();
            return new Timer();
        }
        public void FireDisposedCallback() { _timestamp += 120_000; _callbacks[0].Callback(_callbacks[0].State); }
        public void ReleaseBackoff() => _callbacks[1].Callback(_callbacks[1].State);
        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData("digest")]
    [InlineData("few")]
    [InlineData("many")]
    [InlineData("invalid-hash")]
    [InlineData("missing-hash")]
    public async Task UnusableMetadataUsesFullTransfer(string fault)
    {
        using var server = new LocalHttpServer { HonorRanges = true };
        using var http = new HttpClient();
        var body = Encoding.UTF8.GetBytes("valid full package");
        var hash = Convert.ToBase64String(SHA256.HashData(body));
        var blocks = fault switch
        {
            "few" => $"<Block Hash=\"{hash}\" />",
            "many" => $"<Block Hash=\"{hash}\" /><Block Hash=\"{hash}\" />",
            "invalid-hash" => "<Block Hash=\"AA==\" />",
            "missing-hash" => $"<Block /><Block Hash=\"{hash}\" />",
            _ => $"<Block Hash=\"{hash}\" />"
        };
        var blockSize = fault == "few" ? 4 : 4096;
        var xml = "<BlockMap xmlns=\"http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/AppxWUBlockTable\">"
            + $"<AppxBlockTable BlockSize=\"{blockSize}\">{blocks}</AppxBlockTable></BlockMap>";
        File.WriteAllText(Path.Combine(_root, "BlockMap.xml"), xml);
        using (var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "makecab.exe"),
            "BlockMap.xml blockmap.cab") { WorkingDirectory = _root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true })!)
        {
            await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, process.ExitCode);
        }
        var cab = File.ReadAllBytes(Path.Combine(_root, "blockmap.cab"));
        server.Respond = path => (200, path == "pkg" ? body : cab);
        var target = Path.Combine(_root, "app.msix");
        // Correct local content also exercises malformed maps with no changed block.
        File.WriteAllBytes(target, body);
#pragma warning disable CA5350 // FE3 supplies SHA1 CAB digests.
        var digest = Convert.ToBase64String(SHA1.HashData(fault == "digest" ? [1, 2, 3] : cab));
#pragma warning restore CA5350
        await DeltaDownloadHelper.ApplyDeltaUsingBlockmapAsync(http, server.Url("pkg"), target, server.Url("map"),
            digest, Path.Combine(_root, "cache"), TestContext.Current.CancellationToken);
        Assert.Contains(server.Requests, r => r.Method == "GET" && r.Path == "pkg" && r.Range is null);
        Assert.Equal(body, File.ReadAllBytes(target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullFallbackIsStillVerifiedAgainstIndependentPackageDigest(bool validBody)
    {
        var body = Encoding.UTF8.GetBytes("full payload");
        byte[] invalidCab = [1, 2, 3];
        using var server = new LocalHttpServer { Respond = path => (200, path == "pkg" ? body : invalidCab) };
        var target = Path.Combine(_root, "app.msix");
        File.WriteAllText(target, "old");
#pragma warning disable CA5350 // FE3 supplies SHA1 CAB digests.
        var cabDigest = Convert.ToBase64String(SHA1.HashData(invalidCab));
#pragma warning restore CA5350
        var expected = Convert.ToHexString(SHA256.HashData(validBody ? body : [4, 5, 6]));
        var entry = new FileEntry("app.msix", server.Url("pkg"), [], BlockmapUrl: server.Url("map"),
            BlockmapCabFileDigest: cabDigest);
        var file = new PlannedFile(entry, target, true, expected, PlannedAction.Full, null, Path.Combine(_root, "cache"));
        var fetcher = new FileFetcher(Options.Create(new PackageDownloaderOptions { MaxRetriesPerFile = 1 }),
            NullLogger<FileFetcher>.Instance, TimeProvider.System);
        var result = await fetcher.FetchAsync(file, "product", new RecordingReporter(), TestContext.Current.CancellationToken);
        Assert.Contains(server.Requests, r => r.Method == "GET" && r.Path == "pkg" && r.Range is null);
        Assert.Equal(validBody ? PackageDownloadOutcome.Completed : PackageDownloadOutcome.Failed, result.Outcome);
        if (!validBody)
            Assert.Equal(PackageDownloadFailure.HashMismatch, Assert.IsType<PackageDownloadException>(result.Error).Failure);
    }

    [Fact]
    public async Task MapMatchingOldLocalBytesStillRecoversThroughVerifiedFullTransfer()
    {
        byte[] oldBody = Encoding.UTF8.GetBytes("old payload");
        byte[] newBody = Encoding.UTF8.GetBytes("new payload");
        var mapHash = Convert.ToBase64String(SHA256.HashData(oldBody));
        var xml = "<BlockMap xmlns=\"http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/AppxWUBlockTable\">"
            + $"<AppxBlockTable BlockSize=\"4096\"><Block Hash=\"{mapHash}\" /></AppxBlockTable></BlockMap>";
        File.WriteAllText(Path.Combine(_root, "BlockMap.xml"), xml);
        using (var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "makecab.exe"),
            "BlockMap.xml blockmap.cab") { WorkingDirectory = _root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true })!)
        {
            await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, process.ExitCode);
        }
        var cab = File.ReadAllBytes(Path.Combine(_root, "blockmap.cab"));
        using var server = new LocalHttpServer { HonorRanges = true, Respond = path => (200, path == "pkg" ? newBody : cab) };
        var target = Path.Combine(_root, "app.msix");
        File.WriteAllBytes(target, oldBody);
#pragma warning disable CA5350 // FE3 supplies SHA1 CAB digests.
        var cabDigest = Convert.ToBase64String(SHA1.HashData(cab));
#pragma warning restore CA5350
        var expected = Convert.ToHexString(SHA256.HashData(newBody));
        var entry = new FileEntry("app.msix", server.Url("pkg"), [], BlockmapUrl: server.Url("map"),
            BlockmapCabFileDigest: cabDigest);
        var file = new PlannedFile(entry, target, true, expected, PlannedAction.Full, null, Path.Combine(_root, "cache"));
        var fetcher = new FileFetcher(Options.Create(new PackageDownloaderOptions { MaxRetriesPerFile = 1 }),
            NullLogger<FileFetcher>.Instance, TimeProvider.System);
        var result = await fetcher.FetchAsync(file, "product", new RecordingReporter(), TestContext.Current.CancellationToken);
        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        Assert.Equal(newBody, File.ReadAllBytes(target));
        Assert.Contains(server.Requests, r => r.Method == "GET" && r.Path == "pkg" && r.Range is null);
    }

    [Fact]
    public async Task CancelledMetadataFetchDoesNotStartFullTransfer()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var handler = new CancelMetadataHandler(cancel);
        using var http = new HttpClient(handler);
        var target = Path.Combine(_root, "app.msix");
        File.WriteAllText(target, "old");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DeltaDownloadHelper.ApplyDeltaUsingBlockmapAsync(
            http, "https://example.test/pkg", target, "https://example.test/map", null,
            Path.Combine(_root, "cache"), cancel.Token));
        Assert.Equal(["/map"], handler.Requests);
        Assert.Equal("old", File.ReadAllText(target));
    }

    [Fact]
    public async Task BlockmapCabTransferReportsActivityBeforeCompletion()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var source = new PausingMetadataStream();
        using var handler = new MetadataHandler(() => new StreamContent(source));
        using var http = new HttpClient(handler);
        var activity = 0;
        var transfer = DeltaDownloadHelper.ApplyDeltaUsingBlockmapAsync(http, "https://example.test/pkg",
            Path.Combine(_root, "app.msix"), "https://example.test/map", null, Path.Combine(_root, "cache"),
            cancel.Token, onLocalBlockHashed: () => Interlocked.Increment(ref activity));

        await source.Paused.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var activityDuringTransfer = Volatile.Read(ref activity);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer);

        Assert.True(activityDuringTransfer > 0, "Incoming CAB bytes must keep the attempt's stall timer alive.");
    }

    [Fact]
    public async Task CachedBlockmapCabHashReportsActivity()
    {
        var cache = Directory.CreateDirectory(Path.Combine(_root, "cache")).FullName;
        byte[] cab = new byte[256 * 1024];
        new Random(1).NextBytes(cab);
        File.WriteAllBytes(Path.Combine(cache, "blockmap.cab"), cab);
#pragma warning disable CA5350 // FE3 supplies SHA1 CAB digests.
        var digest = Convert.ToBase64String(SHA1.HashData(cab));
#pragma warning restore CA5350
        using var handler = new MetadataHandler(() => new ByteArrayContent([1, 2, 3]));
        using var http = new HttpClient(handler);
        var activity = 0;

        await DeltaDownloadHelper.ApplyDeltaUsingBlockmapAsync(http, "https://example.test/pkg",
            Path.Combine(_root, "app.msix"), "https://example.test/map", digest, cache,
            TestContext.Current.CancellationToken, onLocalBlockHashed: () => activity++);

        Assert.True(activity > 0, "Hashing a cached CAB must keep the attempt's stall timer alive.");
    }

    private sealed class MetadataHandler(Func<HttpContent> content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content() });
    }

    private sealed class PausingMetadataStream : Stream
    {
        private bool _firstRead = true;
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_firstRead)
            {
                _firstRead = false;
                buffer.Span[0] = 1;
                return 1;
            }
            Paused.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CancelMetadataHandler(CancellationTokenSource cancel) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsolutePath);
            cancel.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(cancellationToken);
        }
    }

    [Fact]
    public async Task CacheIoFailureIsNotReclassifiedAsBrokenMetadata()
    {
        using var server = new LocalHttpServer { Respond = _ => (200, [1, 2, 3]) };
        using var http = new HttpClient();
        var blocked = Path.Combine(_root, "not-a-directory");
        File.WriteAllText(blocked, "keep");
        await Assert.ThrowsAsync<IOException>(() => DeltaDownloadHelper.ApplyDeltaUsingBlockmapAsync(http,
            server.Url("pkg"), Path.Combine(_root, "app.msix"), server.Url("map"), null, blocked,
            TestContext.Current.CancellationToken));
        Assert.Empty(server.Requests);
    }
}
