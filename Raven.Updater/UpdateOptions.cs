using System.Globalization;
using Raven.Core.Updates;

namespace Raven.Updater;

internal sealed record UpdateOptions(int ProcessId, string SourceDirectory, string TargetDirectory,
    string ExecutablePath, string WorkspaceDirectory, string FailureMarkerPath, bool CopyOnly = false, bool RollbackOnly = false,
    string? Digest = null, string? ProxyPipe = null)
{
    public string ArchivePath => Path.Combine(WorkspaceDirectory, "release.zip");
    public string TransactionDirectory => Path.Combine(TargetDirectory, SelfUpdateFiles.TransactionsFolder,
        Path.GetFileName(Path.GetFullPath(WorkspaceDirectory)));
    public IEnumerable<string> Arguments()
    {
        var arguments = new List<string> { "--pid", ProcessId.ToString(CultureInfo.InvariantCulture), "--source", SourceDirectory,
            "--target", TargetDirectory, "--exe", ExecutablePath, "--workspace", WorkspaceDirectory,
            "--failure-marker", FailureMarkerPath };
        if (Digest is not null) { arguments.Add("--digest"); arguments.Add(Digest); }
        if (RollbackOnly) arguments.Add("--rollback-only");
        if (ProxyPipe is not null) { arguments.Add("--proxy-pipe"); arguments.Add(ProxyPipe); }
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
        var hasDigest = values.TryGetValue("--digest", out var digest);
        var hasProxyPipe = values.TryGetValue("--proxy-pipe", out var proxyPipe);
        if (values.Count != 6 + (hasDigest ? 1 : 0) + (hasProxyPipe ? 1 : 0)
            || (hasProxyPipe && string.IsNullOrWhiteSpace(proxyPipe)) || (!hasDigest && !rollbackOnly)
            || !values.TryGetValue("--pid", out var pidText) || !int.TryParse(pidText, out var pid) || pid <= 0
            || !values.TryGetValue("--source", out var source) || !values.TryGetValue("--target", out var target)
            || !values.TryGetValue("--exe", out var exe) || !values.TryGetValue("--workspace", out var workspace)
            || !values.TryGetValue("--failure-marker", out var marker)
            || (hasDigest && (digest!.Length != 71
                || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) || digest.Skip(7).Any(c => !char.IsAsciiHexDigit(c))))
            || new[] { source, target, exe, workspace, marker }.Any(string.IsNullOrWhiteSpace)) return false;
        options = new(pid, source, target, exe, workspace, marker, copyOnly, rollbackOnly, digest, proxyPipe);
        return true;
    }
}
