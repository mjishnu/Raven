using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using System.Text.Json;
using Raven.Core.Updates;

namespace Raven.Updater;

internal sealed class UpdaterRuntime(SelfUpdateProxy? proxy = null) : IUpdaterRuntime
{
    private readonly SelfUpdateProxy _proxy = proxy ?? new();
    public bool IsPrivileged
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public void ValidateTarget(UpdateOptions options) => ValidateTarget(options, AppContext.BaseDirectory);

    internal static void ValidateTarget(UpdateOptions options, string installedDirectory)
    {
        var installed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installedDirectory));
        if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.TargetDirectory)),
                installed, StringComparison.OrdinalIgnoreCase))
            return;

        // An interruption can leave the original installed helper only in its transaction backup.
        // That helper may restore this one owned transaction, never perform a new replacement.
        if (options.CopyOnly && options.RollbackOnly
            && string.Equals(installed, Path.Combine(options.TransactionDirectory, "backup"), StringComparison.OrdinalIgnoreCase))
        {
            Updater.ValidateRecoveryTransaction(options);
            var helper = new SelfUpdateFiles().ResolveFile(options.TransactionDirectory, Path.Combine("backup", "Raven.Updater.exe"));
            if (File.Exists(helper)) return;
        }
        throw new InvalidDataException("The updater can only replace its own installation.");
    }

    public IDisposable OpenMaintenanceSignal() => SelfUpdateFiles.OpenMaintenanceSignal();

    public IUpdatePayload OpenPayload(UpdateOptions options)
    {
        if (options.CopyOnly || IsPrivileged)
        {
            // Never let lower-integrity arguments authenticate a privileged replacement.
            using var client = CreateVerificationClient(_proxy);
            if (!IsOfficialDigestAsync(client, options.Digest).GetAwaiter().GetResult())
                throw new InvalidDataException("The release digest is not published by Raven's latest GitHub release.");
        }
        return ZipUpdatePayload.Open(options.ArchivePath, options.Digest ?? string.Empty, new SelfUpdateFiles());
    }

    internal static HttpClient CreateVerificationClient(SelfUpdateProxy proxy) =>
        new(proxy.CreateHandler()) { Timeout = TimeSpan.FromSeconds(30) };

    internal static async Task<bool> IsOfficialDigestAsync(HttpClient client, string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return false;
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/mjishnu/raven/releases/latest");
        request.Headers.UserAgent.ParseAdd("Raven-Updater");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
        return document.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array
            && assets.EnumerateArray().Any(asset => asset.TryGetProperty("digest", out var published)
                && published.ValueKind == JsonValueKind.String && string.Equals(published.GetString(), digest, StringComparison.OrdinalIgnoreCase));
    }

    public IDisposable AcquireInterlock()
    {
        var mutex = SelfUpdateFiles.OpenMaintenanceSignal();
        try
        {
            try { mutex.WaitOne(); }
            catch (AbandonedMutexException) { }
            return new MutexLease(mutex);
        }
        catch { mutex.Dispose(); throw; }
    }

    public bool WaitForRavenExit(UpdateOptions options, TimeSpan timeout)
        => WaitForRavenExit(options.TargetDirectory, timeout, GetRavenPaths, () => Thread.Sleep(100));

    internal static bool WaitForRavenExit(string targetDirectory, TimeSpan timeout, Func<IEnumerable<string?>> getPaths, Action wait)
    {
        var clock = Stopwatch.StartNew();
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
        do
        {
            var running = false;
            foreach (var path in getPaths())
            {
                if (path is null) return false;
                if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(path))!), target, StringComparison.OrdinalIgnoreCase))
                    running = true;
            }
            if (!running) return true;
            wait();
        } while (clock.Elapsed < timeout);
        return false;
    }

    private static List<string?> GetRavenPaths()
    {
        var paths = new List<string?>();
        foreach (var process in Process.GetProcessesByName("Raven"))
        {
            using (process)
            {
                try { if (!process.HasExited) paths.Add(process.MainModule?.FileName); }
                catch (InvalidOperationException) { } // Exited between enumeration and inspection.
                catch (Win32Exception) { paths.Add(null); } // An uninspectable Raven makes replacement unsafe.
            }
        }
        return paths;
    }

    public bool IsTargetWritable(string directory)
    {
        var probe = Path.Combine(directory, ".raven-write-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            File.Delete(probe);
            return true;
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return false; }
        finally
        {
            try { File.Delete(probe); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public int RunElevatedCopy(UpdateOptions options)
    {
        var start = new ProcessStartInfo(new SelfUpdateFiles().ResolveFile(options.TargetDirectory, "Raven.Updater.exe"))
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = options.TargetDirectory,
        };
        using var handoff = options.RollbackOnly ? null : new SelfUpdateProxyHandoff(_proxy);
        foreach (var argument in (options with { ProxyPipe = handoff?.PipeName }).Arguments()) start.ArgumentList.Add(argument);
        start.ArgumentList.Add("--copy-only");
        using var child = Process.Start(start) ?? throw new IOException("The elevated updater did not start.");
        handoff?.SendAsync(child.Id).GetAwaiter().GetResult();
        child.WaitForExit();
        return child.ExitCode;
    }

    public void Relaunch(UpdateOptions options)
    {
        var start = CreateRelaunchStartInfo(options, Environment.ProcessId);
        using var process = Process.Start(start) ?? throw new IOException("Raven did not restart.");
    }

    internal static ProcessStartInfo CreateRelaunchStartInfo(UpdateOptions options, int updaterPid)
    {
        var start = new ProcessStartInfo(options.ExecutablePath)
        {
            UseShellExecute = true,
            WorkingDirectory = options.TargetDirectory,
        };
        start.ArgumentList.Add("--wait-for-pid");
        start.ArgumentList.Add(updaterPid.ToString(CultureInfo.InvariantCulture));
        return start;
    }

    private sealed class MutexLease(Mutex mutex) : IDisposable
    {
        public void Dispose() { mutex.ReleaseMutex(); mutex.Dispose(); }
    }
}
