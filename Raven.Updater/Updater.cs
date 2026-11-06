using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Raven.Core.Updates;

namespace Raven.Updater;

internal sealed class Updater(UpdateOptions options, IUpdaterRuntime runtime, Action<string> log)
{
    private readonly SelfUpdateFiles _files = new();
    private bool _targetValidated;
    private string RecoveryMarkerPath => Path.Combine(options.TransactionDirectory, "recovery-required");

    public void Run()
    {
        FileStream? lease = null;
        try
        {
            runtime.ValidateTarget(options);
            _targetValidated = true;
            var workspace = Path.GetFullPath(options.WorkspaceDirectory);
            if (!Guid.TryParseExact(Path.GetFileName(workspace), "N", out _)
                || (options.RollbackOnly && !options.CopyOnly)
                || (!options.RollbackOnly && (!File.Exists(_files.ResolveFile(workspace, SelfUpdateFiles.WorkspaceMarker))
                    || !Path.GetFullPath(options.SourceDirectory).StartsWith(workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                || !string.Equals(Path.GetFullPath(options.ExecutablePath), _files.ResolveFile(options.TargetDirectory, "Raven.exe"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid update locations.");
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
            if (!options.CopyOnly && _targetValidated)
            {
                try { runtime.Relaunch(options with { ExecutablePath = _files.ResolveFile(options.TargetDirectory, "Raven.exe") }); }
                catch (Exception launchError) { log($"Could not relaunch Raven: {launchError}"); }
            }
            throw;
        }
        using (lease) RunUpdate();
    }

    private void RunUpdate()
    {
        if (options.CopyOnly)
        {
            // A direct copy-only invocation must also block new UI launches. Do not wait on
            // the parent's owned mutex: opening a handle keeps the maintenance signal alive.
            using var signal = runtime.OpenMaintenanceSignal();
            using var targetLease = AcquireTargetLease();
            if (!runtime.WaitForRavenExit(options, TimeSpan.FromMinutes(2)))
                throw new TimeoutException("Raven is still running; no files were replaced.");
            if (options.RollbackOnly) RestoreTransaction();
            else
            {
                using var payload = runtime.OpenPayload(options);
                using var transactionLease = CreateTransaction();
                ReplaceFiles(payload);
            }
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
            {
                using var targetLease = AcquireTargetLease();
                using var payload = runtime.OpenPayload(options);
                using var transactionLease = CreateTransaction();
                ReplaceFiles(payload);
            }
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
            // Privileged operations never write through a caller-controlled temporary path.
            if (!runtime.IsPrivileged)
            {
                try { File.WriteAllText(Path.Combine(options.WorkspaceDirectory, "completed"), string.Empty); }
                catch (Exception markerError) { log($"Could not mark completed staging: {markerError}"); }
            }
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
                        try { RestoreAndRelaunch(requiresElevation); }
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

    private FileStream AcquireTargetLease()
    {
        var path = _files.ResolveFile(options.TargetDirectory, Path.Combine(SelfUpdateFiles.TransactionsFolder, "lease"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private FileStream CreateTransaction()
    {
        var marker = _files.ResolveFile(options.TargetDirectory,
            Path.Combine(SelfUpdateFiles.TransactionsFolder, Path.GetFileName(options.TransactionDirectory), SelfUpdateFiles.WorkspaceMarker));
        if (Directory.Exists(options.TransactionDirectory))
            throw new IOException("This update transaction already exists.");
        // Old completed backups can include a formerly running updater and are cleaned on the next run.
        _files.CleanupWorkspacesAsync(Path.GetDirectoryName(options.TransactionDirectory)!).GetAwaiter().GetResult();
        Directory.CreateDirectory(options.TransactionDirectory);
        WriteReceipt(marker, Path.GetFullPath(options.TargetDirectory));
        return new FileStream(Path.Combine(options.TransactionDirectory, "lease"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    }

    private void RecordFailure(Exception error)
    {
        log($"Update failed: {error}");
        if (options.CopyOnly || runtime.IsPrivileged) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(options.FailureMarkerPath)!);
            File.WriteAllText(options.FailureMarkerPath, $"{error}\nRecovery transaction: {options.TransactionDirectory}\nStaging workspace: {options.WorkspaceDirectory}");
        }
        catch (Exception markerError) { log($"Could not record update failure: {markerError}"); }
    }

    internal static void ValidateRecoveryTransaction(UpdateOptions options)
    {
        var files = new SelfUpdateFiles();
        var transaction = options.TransactionDirectory;
        var marker = files.ResolveFile(transaction, SelfUpdateFiles.WorkspaceMarker);
        if (!Guid.TryParseExact(Path.GetFileName(transaction), "N", out _)
            || !File.Exists(marker)
            || !string.Equals(File.ReadAllText(marker), Path.GetFullPath(options.TargetDirectory), StringComparison.OrdinalIgnoreCase)
            || !File.Exists(files.ResolveFile(transaction, "added-files.txt"))
            || !Directory.Exists(files.ResolveFile(transaction, "backup"))
            || !(File.Exists(files.ResolveFile(transaction, "recovery-required"))
                || File.Exists(files.ResolveFile(transaction, "replacement-completed"))
                || File.Exists(files.ResolveFile(transaction, "rollback-completed"))))
            throw new InvalidDataException("No owned installation transaction is available for rollback.");
    }

    private void RestoreTransaction()
    {
        ValidateRecoveryTransaction(options);
        var backupRoot = _files.ResolveFile(options.TransactionDirectory, "backup");
        var backups = Directory.GetFiles(backupRoot, "*", SearchOption.AllDirectories)
            .Select(backup => (ResolveManagedTarget(Path.GetRelativePath(backupRoot, backup)),
                _files.ResolveFile(backupRoot, Path.GetRelativePath(backupRoot, backup)))).ToArray();
        var added = File.ReadAllLines(_files.ResolveFile(options.TransactionDirectory, "added-files.txt"))
            .Select(ResolveManagedTarget).ToArray();
        WriteReceipt(RecoveryMarkerPath, backupRoot);
        if (!RollBack(added, backups, log, _files.ResolveFile(options.TransactionDirectory, "discarded")))
        {
            MarkRecoveryRequired();
            throw new IOException("Some original files could not be restored.");
        }
        // Keep a durable receipt for a retry that races or follows completion of this rollback.
        WriteReceipt(Path.Combine(options.TransactionDirectory, "rollback-completed"), string.Empty);
        ClearRecoveryRequired();
        MarkCompleted();
    }

    private void RestoreAndRelaunch(bool requiresElevation)
    {
        if (requiresElevation)
        {
            if (runtime.RunElevatedCopy(options with { RollbackOnly = true }) != 0)
                throw new IOException("The elevated rollback failed or was cancelled.");
        }
        else
        {
            using var targetLease = AcquireTargetLease();
            RestoreTransaction();
        }
        runtime.Relaunch(options);
    }

    private void MarkRecoveryRequired()
    {
        // This directory was created before replacement. Never create it from failed raw arguments.
        try
        {
            if (File.Exists(Path.Combine(options.TransactionDirectory, SelfUpdateFiles.WorkspaceMarker)))
                WriteReceipt(RecoveryMarkerPath, Path.Combine(options.TransactionDirectory, "backup"));
        }
        catch (Exception markerError) { log($"Could not mark retained recovery files: {markerError}"); }
    }

    private void ClearRecoveryRequired()
    {
        try { File.Delete(RecoveryMarkerPath); }
        catch (Exception markerError) { log($"Could not clear retained recovery marker: {markerError}"); }
    }

    private void MarkCompleted() => WriteReceipt(Path.Combine(options.TransactionDirectory, "completed"), string.Empty);

    private static void WriteReceipt(string path, string text)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
        stream.Flush(flushToDisk: true);
    }

    private string ResolveManagedTarget(string relative)
    {
        if (relative.Split('/', '\\')[0].Equals(SelfUpdateFiles.TransactionsFolder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("An update cannot replace its recovery transactions.");
        return _files.ResolveFile(options.TargetDirectory, relative);
    }

    private void ReplaceFiles(IUpdatePayload payload)
    {
        var sources = payload.Files.Where(file => !string.Equals(file, SelfUpdateFiles.ManifestName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(file => string.Equals(file, "Raven.exe", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(file => file, StringComparer.OrdinalIgnoreCase).ToArray();
        if (!sources.Contains("Raven.exe", StringComparer.OrdinalIgnoreCase)
            || !sources.Contains("Raven.Updater.exe", StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("The update must contain Raven and its updater.");
        var manifest = ResolveManagedTarget(SelfUpdateFiles.ManifestName);
        var previous = File.Exists(manifest) ? File.ReadAllLines(manifest) : [];
        var changes = sources.Concat(previous).Append(SelfUpdateFiles.ManifestName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var relative in changes) ResolveManagedTarget(relative);

        var backups = new List<(string target, string backup)>();
        var added = changes.Where(relative => !File.Exists(ResolveManagedTarget(relative))).ToArray();
        var backupRoot = Path.Combine(options.TransactionDirectory, "backup");
        var incoming = Path.Combine(options.TransactionDirectory, "incoming");
        Directory.CreateDirectory(backupRoot);
        // Persist the recovery journal before any original can leave the installation.
        WriteReceipt(Path.Combine(options.TransactionDirectory, "added-files.txt"), string.Join(Environment.NewLine, added));
        WriteReceipt(RecoveryMarkerPath, backupRoot);
        try
        {
            // Verify all incoming bytes before touching the installation. Only complete files
            // become visible, and Raven.exe is published after its dependencies.
            foreach (var relative in sources)
            {
                var staged = _files.ResolveFile(incoming, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                CopyWithRetry(payload, relative, staged);
            }
            File.WriteAllLines(_files.ResolveFile(incoming, SelfUpdateFiles.ManifestName), sources);
            foreach (var relative in changes.OrderBy(file => string.Equals(file, "Raven.exe", StringComparison.OrdinalIgnoreCase) ? 0 : 1))
            {
                var target = ResolveManagedTarget(relative);
                if (!File.Exists(target)) continue;
                var backup = _files.ResolveFile(backupRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                // Same-volume renames also work for the currently executing installed helper.
                File.Move(target, backup);
                backups.Add((target, backup));
            }
            foreach (var relative in sources.Append(SelfUpdateFiles.ManifestName))
            {
                log($"Replacing update file: {relative}");
                var target = ResolveManagedTarget(relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(_files.ResolveFile(incoming, relative), target);
            }
            WriteReceipt(Path.Combine(options.TransactionDirectory, "replacement-completed"), string.Empty);
            ClearRecoveryRequired();
            MarkCompleted();
        }
        catch
        {
            if (!RollBack(added.Select(ResolveManagedTarget), backups, log, _files.ResolveFile(options.TransactionDirectory, "discarded")))
                MarkRecoveryRequired();
            else { ClearRecoveryRequired(); MarkCompleted(); }
            throw;
        }
    }

    private void CopyWithRetry(IUpdatePayload payload, string relative, string target)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                byte[] expected;
                using (var source = payload.OpenRead(relative))
                using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    var buffer = new byte[81920];
                    int count;
                    while ((count = source.Read(buffer)) > 0)
                    {
                        output.Write(buffer, 0, count);
                        hash.AppendData(buffer, 0, count);
                    }
                    output.Flush(flushToDisk: true);
                    expected = hash.GetHashAndReset();
                }
                using var copied = File.OpenRead(target);
                if (!CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(copied)))
                    throw new IOException($"Copied file failed verification: {relative}");
                return;
            }
            catch (IOException error) when (attempt < 4)
            {
                log($"Copy attempt {attempt + 1} failed: {error.Message}");
                Thread.Sleep(100 * (attempt + 1));
            }
        }
    }

    internal static bool RollBack(IEnumerable<string> added, IEnumerable<(string target, string backup)> backups,
        Action<string> log, string? discardedRoot = null)
    {
        var restored = true;
        foreach (var file in added)
        {
            try { File.Delete(file); }
            catch (Exception error) { restored = false; log($"Rollback delete failed for {file}: {error}"); }
        }
        foreach (var (target, backup) in backups.Reverse()
            .OrderBy(pair => string.Equals(Path.GetFileName(pair.target), "Raven.exe", StringComparison.OrdinalIgnoreCase) ? 1 : 0))
        {
            string? staged = null;
            try
            {
                var stagingRoot = discardedRoot ?? Path.GetDirectoryName(target)!;
                Directory.CreateDirectory(stagingRoot);
                staged = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
                // Preserve both the original backup and the visible target until a complete restore
                // copy is durable. A stopped rollback can safely repeat from the same originals.
                using (var input = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    input.CopyTo(output);
                    output.Flush(flushToDisk: true);
                }
                if (discardedRoot is not null && File.Exists(target))
                    File.Move(target, Path.Combine(discardedRoot, Guid.NewGuid().ToString("N")));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(staged, target, overwrite: true);
            }
            catch (Exception error) { restored = false; log($"Rollback restore failed for {target}: {error}"); }
            finally
            {
                if (staged is not null)
                {
                    try { File.Delete(staged); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
        return restored;
    }
}
