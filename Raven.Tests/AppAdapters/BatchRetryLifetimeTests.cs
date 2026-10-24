using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.Platform;
using Raven.Models;
using Raven.Services;
using Raven.Tests.Jobs;
using Raven.ViewModels;
using StoreListings.Library;
namespace Raven.Tests.AppAdapters;
public sealed class BatchRetryLifetimeTests
{

    [Fact]
    public async Task OldViewModelFinalizer_DoesNotResetReadmittedPendingRetry()
    {
        using var h = new Harness();
        using var dispatcher = new BatchCompletionDispatcher(() => h.Resolver.LastToken);
        using var manager = new DownloadManagerService(dispatcher, new MemoryDownloadListStore(), MemoryDownloadListStore.DownloaderOptions, NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
        using var service = new BatchUpdateService(h.Runner, manager, NullLogger<BatchUpdateService>.Instance, dispatcher,
            new UpdateSessionLock(new RavenPaths(h.WorkDir, h.WorkDir), TimeProvider.System));
        var model = new UpdatesViewModel(null!, new TestLocale(), null!, service, manager, dispatcher,
            NullLogger<UpdatesViewModel>.Instance, TestLocalizer.Instance);
        var row = new UpdateItem(TestLocalizer.Instance) { ProductId = Harness.ProductId, Title = "Contoso", IsSelected = true };
        model.AvailableUpdates.Add(row);
        model.SelectedCount = 1;
        h.Resolver.Reason = DownloadUrlFailureReason.StoreQueryFailed;
        Task first = null!;
        dispatcher.Inner.Execute(() => first = model.CheckForUpdatesOrUpdateCommand.ExecuteAsync(null));
        Task? second = null;
        using var nextGate = new ManualResetEventSlim();
        var nextEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await dispatcher.CompletionEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            dispatcher.Inner.Drain(); // Terminal Failed has applied; old completion is not enqueued.
            Assert.Equal(DownloadStatus.Failed, row.Status);
            Assert.True(row.IsCheckboxEnabled);
            row.IsSelected = true;
            model.SelectedCount = 1;
            h.Resolver.Reason = null;
            h.Resolver.OnResolve = () => { nextEntered.TrySetResult(); nextGate.Wait(TestContext.Current.CancellationToken); };
            dispatcher.Inner.Execute(() => second = model.CheckForUpdatesOrUpdateCommand.ExecuteAsync(null));
            await nextEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            dispatcher.Inner.Drain();
            Assert.NotNull(row.Job); // New attempt subscribed and remains resolving.
            dispatcher.ReleaseCompletion.Set();
            await first;
            dispatcher.Inner.Drain();
            Assert.True(row.Job is not null && row.Status == DownloadStatus.Pending,
                $"new retry after old completion: Job present={row.Job is not null}; row status={row.Status}; authoritative active={manager.GetDownload(row.ProductId)?.IsActive}");
        }
        finally
        {
            dispatcher.ReleaseCompletion.Set();
            nextGate.Set();
            await first;
            if (second is not null) await second;
            dispatcher.Inner.Drain();
        }
    }
}
