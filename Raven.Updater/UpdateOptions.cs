using System.Globalization;

namespace Raven.Updater;

internal sealed record UpdateOptions(int ProcessId, string SourceDirectory, string TargetDirectory,
    string ExecutablePath, string WorkspaceDirectory, string FailureMarkerPath, bool CopyOnly = false, bool RollbackOnly = false)
{
    public IEnumerable<string> Arguments()
    {
        var arguments = new List<string> { "--pid", ProcessId.ToString(CultureInfo.InvariantCulture), "--source", SourceDirectory,
            "--target", TargetDirectory, "--exe", ExecutablePath, "--workspace", WorkspaceDirectory,
            "--failure-marker", FailureMarkerPath };
        if (RollbackOnly) arguments.Add("--rollback-only");
        return arguments;
    }

    public static bool TryParse(string[] args, out UpdateOptions? options)
    {
        options = null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var copyOnly = false;
        var rollbackOnly = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--copy-only") { if (copyOnly) return false; copyOnly = true; continue; }
            if (args[i] == "--rollback-only") { if (rollbackOnly) return false; rollbackOnly = true; continue; }
            if (i + 1 >= args.Length || !values.TryAdd(args[i], args[++i])) return false;
        }
        if (rollbackOnly && !copyOnly) return false;
        if (values.Count != 6 || !values.TryGetValue("--pid", out var pidText) || !int.TryParse(pidText, out var pid) || pid <= 0
            || !values.TryGetValue("--source", out var source) || !values.TryGetValue("--target", out var target)
            || !values.TryGetValue("--exe", out var exe) || !values.TryGetValue("--workspace", out var workspace)
            || !values.TryGetValue("--failure-marker", out var marker)
            || new[] { source, target, exe, workspace, marker }.Any(string.IsNullOrWhiteSpace)) return false;
        options = new(pid, source, target, exe, workspace, marker, copyOnly, rollbackOnly);
        return true;
    }
}
