using Microsoft.Extensions.Logging;

namespace Raven.Helpers;

public static class TaskExtensions
{
    public static async Task RunAndLog(this Task task, ILogger logger, string operation)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception error) { logger.LogError(error, "{Operation} failed", operation); }
    }
}
