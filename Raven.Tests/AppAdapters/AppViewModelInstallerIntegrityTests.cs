using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.Jobs;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed partial class AppViewModelTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedUnpackagedInstaller_OffersDownloadRetryForTheOriginalBuild(bool retry)
    {
        _product.InstallerType = InstallerType.Unpackaged;
        var downloader = new InstallerDownloader(_downloads, _h.WorkDir, corruptFirstDownload: true);
        var runner = new PackageJobRunner(_h.Resolver, downloader, _h.Installer, _downloads,
            NullLogger<PackageJobRunner>.Instance, _h.Registration);
        var model = CreateModel(runner: runner);
        try
        {
            await model.LoadAsync(_product);
            model.SelectedVersion = X86Target;
            _dialogs.OnConfirm = () =>
            {
                var failedDownload = _dialogs.LastTitle == "AppPage_Error_DownloadFailedTitle";
                if (failedDownload) model.SelectedVersion = OtherTarget;
                _dialogs.ConfirmResult = failedDownload && retry;
            };
            await RunInstallerActionAsync(model);

            Assert.Contains("AppPage_Error_DownloadFailedTitle", _dialogs.ConfirmTitles);
            var item = _downloads.GetDownload(_product.ProductId)!;
            if (retry)
            {
                Assert.Equal(2, _h.Resolver.Calls);
                Assert.Equal(X86Target, _h.Resolver.LastVersionTarget);
                Assert.Equal(X86Target, item.VersionTarget);
                Assert.Equal(DownloadStatus.Completed, item.Status);
                Assert.Contains("AppPage_Manual_Install_Title", _dialogs.ConfirmTitles);
            }
            else
            {
                Assert.Equal(DownloadStatus.Failed, item.Status);
                Assert.Empty(item.DownloadedFiles);
                Assert.Equal(PackageJobStage.Download, item.PersistedError?.Stage);
                Assert.Equal(nameof(PackageDownloadException), item.PersistedError?.ExceptionType);
                Assert.Equal("Download_Status_HashMismatch", item.FailureReason);
                Assert.DoesNotContain("AppPage_Manual_Install_Title", _dialogs.ConfirmTitles);
            }
            Assert.False(_h.Installer.WasCalled);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task VerifiedUnpackagedInstaller_CannotChangeDuringTheLaunchConfirmation()
    {
        _product.InstallerType = InstallerType.Unpackaged;
        var downloader = new InstallerDownloader(_downloads, _h.WorkDir, corruptFirstDownload: false);
        var runner = new PackageJobRunner(_h.Resolver, downloader, _h.Installer, _downloads,
            NullLogger<PackageJobRunner>.Instance, _h.Registration);
        var model = CreateModel(runner: runner);
        var modificationBlocked = false;
        try
        {
            await model.LoadAsync(_product);
            _dialogs.OnConfirm = () =>
            {
                if (_dialogs.LastTitle != "AppPage_Manual_Install_Title") return;
                try { File.WriteAllText(downloader.InstallerPath!, "changed during confirmation"); }
                catch (IOException) { modificationBlocked = true; }
                _dialogs.ConfirmResult = false;
            };
            await RunInstallerActionAsync(model);

            Assert.True(modificationBlocked);
            Assert.Contains("AppPage_Manual_Install_Title", _dialogs.ConfirmTitles);
            Assert.DoesNotContain("AppPage_Error_DownloadFailedTitle", _dialogs.ConfirmTitles);
            File.WriteAllText(downloader.InstallerPath!, "the launch lease has been released");
        }
        finally { model.Unload(); }
    }

    private async Task RunInstallerActionAsync(AppViewModel model)
    {
        // File hashing awaits real disk I/O; preserve the UI context for its continuation.
        var context = new InstallerUiContext(_dispatcher);
        Task job = Task.CompletedTask;
        context.Run(() => job = model.PrimaryActionCommand.ExecuteAsync(null));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!job.IsCompleted && DateTime.UtcNow < deadline)
        {
            context.Drain();
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
        context.Drain();
        Assert.True(job.IsCompleted, "The installer action did not finish.");
        await job;
    }

    private sealed class InstallerUiContext(TestUiDispatcher dispatcher) : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _pending = new();
        public override void Post(SendOrPostCallback callback, object? state) => _pending.Enqueue((callback, state));

        public void Run(Action action)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try { dispatcher.Execute(action); }
            finally { SetSynchronizationContext(previous); }
        }

        public void Drain()
        {
            while (_pending.TryDequeue(out var posted))
                Run(() => posted.Callback(posted.State));
            Run(dispatcher.Drain);
        }
    }

    private sealed class InstallerDownloader(IDownloadRecordStore records, string workDir, bool corruptFirstDownload) : IPackageDownloader
    {
        private bool _corruptNext = corruptFirstDownload;
        public string? InstallerPath { get; private set; }

        public Task<PackageDownloadResult> DownloadAsync(FileEntry entry, DownloadRecordSnapshot record,
            IPackageJobReporter reporter, CancellationToken cancellationToken)
        {
            var path = Path.Combine(workDir, entry.FileName);
            InstallerPath = path;
            const string verifiedContent = "verified installer fixture";
            File.WriteAllText(path, _corruptNext ? "changed after download verification" : verifiedContent);
            _corruptNext = false;
            records.DownloadStarted(record.ProductId, workDir, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path });
            records.FileVerified(record.ProductId, path,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(verifiedContent))), isMainPackage: true);
            return Task.FromResult(new PackageDownloadResult(PackageDownloadOutcome.Completed,
                workDir, workDir, [], path));
        }
    }
}
