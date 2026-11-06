using Raven.Updater;

if (!UpdateOptions.TryParse(args, out var options) || options is null) return 1;
var runtime = new UpdaterRuntime();
var logPath = Path.Combine(Path.GetDirectoryName(options.FailureMarkerPath)!, "updater.log");
void WriteLog(string message)
{
    if (options.CopyOnly || runtime.IsPrivileged) return;
    try { Directory.CreateDirectory(Path.GetDirectoryName(logPath)!); File.AppendAllText(logPath, $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}"); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
}

try
{
    // Receive before taking the staging lease or waiting for the UI process to exit.
    runtime = new UpdaterRuntime(await Raven.Core.Updates.SelfUpdateProxyHandoff.ReceiveAsync(options.ProxyPipe));
    new Updater(options, runtime, WriteLog).Run();
    WriteLog("Update completed.");
    return 0;
}
catch (Exception error)
{
    WriteLog($"Update failed: {error}");
    return 1;
}
