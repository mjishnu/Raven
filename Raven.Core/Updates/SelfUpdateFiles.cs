using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Raven.Core.Updates;

/// <summary>UI-free filesystem rules shared with the standalone updater.</summary>
public sealed partial class SelfUpdateFiles
{
    public const string ManifestName = "raven-release-files.txt";
    public const string WorkspaceMarker = ".raven-update";
    public const string FailureMarker = "self-update-failed.txt";

    /// <summary>Machine-wide maintenance: no session may launch Raven while an updater replaces its files.</summary>
    public const string InterlockName = @"Global\Raven.SelfUpdate";
    public const string TransactionsFolder = ".raven-updates";

    public static bool IsUpdateActive()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            // Presence needs no write access, including when an elevated updater created the signal.
            if (!MutexAcl.TryOpenExisting(InterlockName, MutexRights.Synchronize, out var mutex)) return false;
            mutex.Dispose();
            return true;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>Keeps the maintenance signal alive across sessions, users and elevation handoffs.</summary>
    public static Mutex OpenMaintenanceSignal()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Self-update maintenance requires Windows.");
        return OpenWindowsMaintenanceSignal();
    }

    [SupportedOSPlatform("windows")]
    private static Mutex OpenWindowsMaintenanceSignal()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User?.Value ?? throw new InvalidOperationException("The current Windows user has no SID.");
        var security = new MutexSecurity();
        // Only coordination rights cross accounts; owners, administrators and SYSTEM retain control.
        security.SetSecurityDescriptorSddlForm($"D:P(A;;GA;;;{user})(A;;GA;;;BA)(A;;GA;;;SY)(A;;0x00100001;;;AU)");
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var mutex = MutexAcl.Create(false, InterlockName, out var created, security);
                if (!created) return mutex;
                try
                {
                    // Setting LABEL information needs WRITE_OWNER, not the audit privilege that
                    // MutexAcl.Create requests for a SACL. Lower even an elevated creator to Medium.
                    var descriptor = new RawSecurityDescriptor("S:(ML;;NW;;;ME)");
                    var bytes = new byte[descriptor.BinaryLength];
                    descriptor.GetBinaryForm(bytes, 0);
                    if (!SetKernelObjectSecurity(mutex.SafeWaitHandle, 0x10, bytes)) // LABEL_SECURITY_INFORMATION
                        throw new Win32Exception(Marshal.GetLastPInvokeError());
                    return mutex;
                }
                catch { mutex.Dispose(); throw; }
            }
            catch (UnauthorizedAccessException)
            {
                // An existing signal may grant only synchronization, rather than full control.
                try { return MutexAcl.OpenExisting(InterlockName, MutexRights.Synchronize | MutexRights.Modify); }
                catch (WaitHandleCannotBeOpenedException) when (attempt < 2)
                {
                    // Its last owner closed it between creation and opening; retry creation.
                }
            }
        }
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetKernelObjectSecurity(SafeWaitHandle handle, uint securityInformation,
        [In] byte[] securityDescriptor);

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
            // A junction above the install/workspace root can redirect the whole transaction too.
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
