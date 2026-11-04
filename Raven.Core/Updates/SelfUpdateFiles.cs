namespace Raven.Core.Updates;

/// <summary>UI-free filesystem rules shared with the standalone updater.</summary>
public sealed class SelfUpdateFiles
{
    public const string ManifestName = "raven-release-files.txt";
    public const string WorkspaceMarker = ".raven-update";
    public const string FailureMarker = "self-update-failed.txt";

    /// <summary>The mutex the updater holds while it replaces files; a background run must not start or continue then.</summary>
    public const string InterlockName = @"Local\Raven.SelfUpdate";

    public string ResolveSourceDirectory(string extractPath)
    {
        var entries = Directory.GetFileSystemEntries(extractPath);
        return entries.Length == 1 && Directory.Exists(entries[0]) ? entries[0] : extractPath;
    }

    public string ResolveFile(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)
            || relative.Split('/', '\\').Any(p => p is ".." or "." || p.Contains(':')))
            throw new InvalidDataException("Invalid update file path.");
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(fullRoot, relative));
        if (!path.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Update file escapes its root.");
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if ((File.Exists(current) || Directory.Exists(current))
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Update paths must not contain links.");
            if (string.Equals(current.TrimEnd(Path.DirectorySeparatorChar), fullRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                break;
        }
        return path;
    }

    public bool TryDeleteWorkspace(string workspace)
    {
        try
        {
            if (!Guid.TryParseExact(Path.GetFileName(workspace), "N", out _)
                || !File.Exists(Path.Combine(workspace, WorkspaceMarker)))
                return false;
            // Refuse links before recursively deleting anything.
            ResolveFile(workspace, WorkspaceMarker);
            var entries = Directory.GetFileSystemEntries(workspace, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 });
            foreach (var entry in entries)
                ResolveFile(workspace, Path.GetRelativePath(workspace, entry));
            // Keep ownership proof until every payload/runner file is gone, including on sharing failures.
            foreach (var file in entries.Where(File.Exists))
                if (!string.Equals(file, Path.Combine(workspace, WorkspaceMarker), StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(file, Path.Combine(workspace, "lease"), StringComparison.OrdinalIgnoreCase))
                    File.Delete(file);
            foreach (var directory in entries.Where(Directory.Exists).OrderByDescending(p => p.Length))
                Directory.Delete(directory);
            File.Delete(Path.Combine(workspace, "lease"));
            File.Delete(Path.Combine(workspace, WorkspaceMarker));
            Directory.Delete(workspace);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (InvalidDataException) { return false; }
    }

    public async Task CleanupWorkspacesAsync(string root, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(root)) return;
        foreach (var workspace in Directory.GetDirectories(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileName(workspace), "N", out _)
                || !File.Exists(Path.Combine(workspace, WorkspaceMarker))) continue;
            if (File.Exists(Path.Combine(workspace, "recovery-required"))) continue;
            if (!File.Exists(Path.Combine(workspace, "completed"))
                && Directory.GetCreationTimeUtc(workspace) > DateTime.UtcNow.AddDays(-1)) continue;
            // The runner may still be exiting when Raven starts. Retry just that owned workspace.
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    using var lease = new FileStream(Path.Combine(workspace, "lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Delete);
                    // The updater can create recovery protection while this acquisition waits.
                    // Check under the lease, before deleting any backup or marker.
                    if (File.Exists(Path.Combine(workspace, "recovery-required"))) break;
                    if (TryDeleteWorkspace(workspace)) break;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { break; }
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
