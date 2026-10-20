using Raven.Core.Updates;
using Raven.Updater;

if (!UpdateOptions.TryParse(args, out var options) || options is null) return 1;
var logPath = Path.Combine(Path.GetDirectoryName(options.FailureMarkerPath)!, "updater.log");
void WriteLog(string message)
{
    try { Directory.CreateDirectory(Path.GetDirectoryName(logPath)!); File.AppendAllText(logPath, $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}"); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
}

var files = new SelfUpdateFiles();
try
{
    var workspace = Path.GetFullPath(options.WorkspaceDirectory);
    if (!Guid.TryParseExact(Path.GetFileName(workspace), "N", out _)
        || !File.Exists(files.ResolveFile(workspace, SelfUpdateFiles.WorkspaceMarker))
        || !Path.GetFullPath(options.SourceDirectory).StartsWith(workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(Path.GetFullPath(options.ExecutablePath), files.ResolveFile(options.TargetDirectory, "Raven.exe"), StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Invalid update locations.");
    // The app owns this lease until handoff. The copy-only child shares its parent's workspace.
    FileStream? lease = null;
    if (!options.CopyOnly)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { lease = new FileStream(Path.Combine(workspace, "lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.None); break; }
            catch (IOException) when (attempt < 100) { Thread.Sleep(100); }
        }
    }
    using (lease)
        new Updater(options, new UpdaterRuntime(), WriteLog).Run();
    WriteLog("Update completed.");
    return 0;
}
catch (Exception error)
{
    WriteLog($"Update failed: {error}");
    return 1;
}
