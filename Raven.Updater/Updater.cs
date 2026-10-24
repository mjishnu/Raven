using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Raven.Core.Updates;

namespace Raven.Updater;

internal sealed class Updater(UpdateOptions options, IUpdaterRuntime runtime, Action<string> log)
{
    private readonly SelfUpdateFiles _files = new();
    private string RecoveryMarkerPath => Path.Combine(options.WorkspaceDirectory, "recovery-required");

    public void Run()
    {
        FileStream? lease = null;
        try
        {
            var workspace = Path.GetFullPath(options.WorkspaceDirectory);
            if (!Guid.TryParseExact(Path.GetFileName(workspace), "N", out _)
                || !File.Exists(_files.ResolveFile(workspace, SelfUpdateFiles.WorkspaceMarker))
                || !Path.GetFullPath(options.SourceDirectory).StartsWith(workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetFullPath(options.ExecutablePath), _files.ResolveFile(options.TargetDirectory, "Raven.exe"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid update locations.");
            // The app owns this lease until handoff. The copy-only child shares its parent's workspace.
            if (!options.CopyOnly)
            {
                for (var attempt = 0; ; attempt++)
                {
                    try { lease = new FileStream(Path.Combine(workspace, "lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.None); break; }
                    catch (IOException) when (attempt < 100) { Thread.Sleep(100); }
                }
            }
        }
        catch (Exception error)
        {
            lease?.Dispose();
            RecordFailure(error);
            if (!options.CopyOnly)
            {
                try { runtime.Relaunch(options); }
                catch (Exception launchError) { log($"Could not relaunch Raven: {launchError}"); }
            }
            throw;
        }
        using (lease)
            RunUpdate();
    }

    private void RunUpdate()
    {
        if (options.CopyOnly)
        {
            // The elevated child may start long after the parent's check (for example at UAC).
            // Its parent already owns the interlock; recheck processes without reacquiring it.
            if (!runtime.WaitForRavenExit(options, TimeSpan.FromMinutes(2)))
                throw new TimeoutException("Raven is still running; no files were replaced.");
            if (options.RollbackOnly) RestoreCompletedReplacement();
            else ReplaceFiles();
            return;
        }
        IDisposable? interlock = null;
        Exception? failure = null;
        var replacementCompleted = false;
        var requiresElevation = false;
        try
        {
            interlock = runtime.AcquireInterlock();
            if (!runtime.WaitForRavenExit(options, TimeSpan.FromMinutes(2)))
                throw new TimeoutException("Raven is still running; no files were replaced.");
            requiresElevation = !runtime.IsTargetWritable(options.TargetDirectory);
            if (!requiresElevation)
                ReplaceFiles();
            else if (runtime.RunElevatedCopy(options) != 0)
                throw new IOException("The elevated file replacement failed or was cancelled.");
            replacementCompleted = true;
        }
        catch (Exception error)
        {
            failure = error;
            RecordFailure(error);
        }
        finally
        {
            try { File.WriteAllText(Path.Combine(options.WorkspaceDirectory, "completed"), string.Empty); }
            catch (Exception markerError) { log($"Could not mark completed staging: {markerError}"); }
            try { runtime.Relaunch(options); }
            catch (Exception launchError)
            {
                log($"Could not relaunch Raven: {launchError}");
                if (failure is null)
                {
                    failure = launchError;
                    RecordFailure(launchError);
                    if (replacementCompleted)
                    {
                        try
                        {
                            RestoreAndRelaunch(requiresElevation);
                        }
                        catch (Exception recoveryError)
                        {
                            log($"Could not restore/relaunch the old Raven: {recoveryError}");
                            MarkRecoveryRequired();
                        }
                    }
                }
            }
            finally { interlock?.Dispose(); }
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private void RecordFailure(Exception error)
    {
        log($"Update failed: {error}");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(options.FailureMarkerPath)!);
            File.WriteAllText(options.FailureMarkerPath, $"{error}\nRecovery workspace: {options.WorkspaceDirectory}");
        }
        catch (Exception markerError) { log($"Could not record update failure: {markerError}"); }
    }

    private void RestoreCompletedReplacement()
    {
        var backupRoot = Path.Combine(options.WorkspaceDirectory, "backup");
        var backups = Directory.GetFiles(backupRoot, "*", SearchOption.AllDirectories)
            .Select(backup => (_files.ResolveFile(options.TargetDirectory, Path.GetRelativePath(backupRoot, backup)),
                _files.ResolveFile(backupRoot, Path.GetRelativePath(backupRoot, backup)))).ToArray();
        var originals = backups.Select(pair => pair.Item1).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = Directory.GetFiles(options.SourceDirectory, "*", SearchOption.AllDirectories)
            .Select(source => Path.GetRelativePath(options.SourceDirectory, source)).Append(SelfUpdateFiles.ManifestName)
            .Select(relative => _files.ResolveFile(options.TargetDirectory, relative)).Where(target => !originals.Contains(target));
        File.WriteAllText(RecoveryMarkerPath, backupRoot);
        if (!RollBack(added, backups, log))
        {
            MarkRecoveryRequired();
            throw new IOException("Some original files could not be restored.");
        }
        ClearRecoveryRequired();
    }

    private void RestoreAndRelaunch(bool requiresElevation)
    {
        if (requiresElevation)
        {
            if (runtime.RunElevatedCopy(options with { RollbackOnly = true }) != 0)
                throw new IOException("The elevated rollback failed or was cancelled.");
        }
        else RestoreCompletedReplacement();
        runtime.Relaunch(options);
    }

    private void MarkRecoveryRequired()
    {
        try { File.WriteAllText(RecoveryMarkerPath, Path.Combine(options.WorkspaceDirectory, "backup")); }
        catch (Exception markerError) { log($"Could not mark retained recovery files: {markerError}"); }
    }

    private void ClearRecoveryRequired()
    {
        try { File.Delete(RecoveryMarkerPath); }
        catch (Exception markerError) { log($"Could not clear retained recovery marker: {markerError}"); }
    }

    private void ReplaceFiles()
    {
        var sources = Directory.GetFiles(options.SourceDirectory, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(options.SourceDirectory, file))
            .Where(file => !string.Equals(file, SelfUpdateFiles.ManifestName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(file => string.Equals(file, "Raven.exe", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(file => file, StringComparer.OrdinalIgnoreCase).ToArray();
        if (!sources.Contains("Raven.exe", StringComparer.OrdinalIgnoreCase)
            || !sources.Contains("Raven.Updater.exe", StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("The update must contain Raven and its updater.");
        var manifest = _files.ResolveFile(options.TargetDirectory, SelfUpdateFiles.ManifestName);
        var previous = File.Exists(manifest) ? File.ReadAllLines(manifest) : [];
        var orphans = previous.Except(sources, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var file in sources)
            _files.ResolveFile(options.SourceDirectory, file);
        foreach (var file in sources.Concat(previous).Append(SelfUpdateFiles.ManifestName))
            _files.ResolveFile(options.TargetDirectory, file);

        var backups = new List<(string target, string backup)>();
        var added = new List<string>();
        var backupRoot = Path.Combine(options.WorkspaceDirectory, "backup");
        // Persist before any target change; failure to create this guard aborts replacement.
        File.WriteAllText(RecoveryMarkerPath, backupRoot);
        try
        {
            foreach (var relative in sources.Concat(orphans).Append(SelfUpdateFiles.ManifestName).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var target = _files.ResolveFile(options.TargetDirectory, relative);
                if (File.Exists(target))
                {
                    var backup = _files.ResolveFile(backupRoot, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    if (string.Equals(relative, "Raven.exe", StringComparison.OrdinalIgnoreCase))
                        File.Move(target, backup); // Rename the old executable before replacing it.
                    else
                        File.Copy(target, backup);
                    backups.Add((target, backup));
                }
                else
                    added.Add(target);

                if (string.Equals(relative, SelfUpdateFiles.ManifestName, StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllLines(target, sources);
                }
                else if (sources.Contains(relative, StringComparer.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    var source = _files.ResolveFile(options.SourceDirectory, relative);
                    CopyWithRetry(source, target);
                    using var sourceStream = File.OpenRead(source);
                    using var targetStream = File.OpenRead(target);
                    if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(sourceStream), SHA256.HashData(targetStream)))
                        throw new IOException($"Copied file failed verification: {relative}");
                }
                else
                    File.Delete(target);
            }
            ClearRecoveryRequired();
        }
        catch
        {
            if (!RollBack(added, backups, log))
            {
                // Keep the last good copies if any file could not be restored.
                MarkRecoveryRequired();
            }
            else ClearRecoveryRequired();
            throw;
        }
    }

    private void CopyWithRetry(string source, string target)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { File.Copy(source, target, overwrite: true); return; }
            catch (IOException error) when (attempt < 4)
            {
                log($"Copy attempt {attempt + 1} failed: {error.Message}");
                Thread.Sleep(100 * (attempt + 1));
            }
        }
    }

    internal static bool RollBack(IEnumerable<string> added, IEnumerable<(string target, string backup)> backups, Action<string> log)
    {
        var restored = true;
        foreach (var file in added)
        {
            try { File.Delete(file); }
            catch (Exception error) { restored = false; log($"Rollback delete failed for {file}: {error}"); }
        }
        foreach (var (target, backup) in backups.Reverse())
        {
            try { File.Copy(backup, target, overwrite: true); }
            catch (Exception error) { restored = false; log($"Rollback restore failed for {target}: {error}"); }
        }
        return restored;
    }
}
