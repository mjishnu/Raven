using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;
using Raven.Core.Jobs;

namespace Raven.Services;

/// <summary>
/// Runs an auto-update pass's jobs as owner jobs: claimed in <see cref="DownloadManagerService"/>,
/// shown in Downloads and limited by the same <see cref="JobSlots"/> as manual updates.
/// </summary>
public sealed class AutoUpdateJobs(
    DownloadManagerService downloads,
    PackageJobRunner runner,
    JobSlots slots,
    IUiDispatcher dispatcher,
    ILogger<AutoUpdateJobs> logger) : IAutoUpdateJobs
{
    public async Task<AutoUpdateJobResult> RunAsync(PackageJobRequest request, CancellationToken cancellationToken)
    {
        // The claim's token source is cancelled from Downloads; the pass's token by self-update or handover.
        using var claim = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (downloads.TryBeginJob(request, claim, isFromUpdateFlow: true) is not { } item)
            return AutoUpdateJobResult.ClaimedElsewhere;

        var reporter = new DownloadItemJobReporter(downloads, item, dispatcher);
        IDisposable? slot = null;
        PackageJobResult result;
        try
        {
            slot = await slots.EnterAsync(claim.Token).ConfigureAwait(false);
            result = await runner.RunAsync(request, reporter, claim.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (claim.IsCancellationRequested)
        {
            // Cancelled while waiting for a slot: the runner never started, so end the row here.
            result = new(PackageJobOutcome.Cancelled, PackageJobStage.Resolve);
            reporter.Finished(result);
        }
        finally
        {
            slot?.Dispose();
            downloads.EndJob(request.ProductId, claim);
        }

        // Only the claim's own cancel is the user's; the pass's token cancels the claim too.
        if (result.Outcome == PackageJobOutcome.Cancelled && claim.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Auto-update job cancelled from Downloads | ProductId={ProductId}", request.ProductId);
            return AutoUpdateJobResult.UserCancelled;
        }
        return new(result);
    }

    // The removal runs later on the UI thread; a job that claimed the product since then keeps it.
    public void Discard(string productId) => downloads.RemoveDownload(productId, keepIfClaimed: true);
}
