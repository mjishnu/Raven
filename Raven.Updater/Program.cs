using Raven.Updater;

if (!UpdateOptions.TryParse(args, out var options) || options is null) return 1;
var logPath = Path.Combine(Path.GetDirectoryName(options.FailureMarkerPath)!, "updater.log");
void WriteLog(string message)
{
    try { Directory.CreateDirectory(Path.GetDirectoryName(logPath)!); File.AppendAllText(logPath, $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}"); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
}

try
{
    new Updater(options, new UpdaterRuntime(), WriteLog).Run();
    WriteLog("Update completed.");
    return 0;
}
catch (Exception error)
{
    WriteLog($"Update failed: {error}");
    return 1;
}
