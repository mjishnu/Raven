using System.ComponentModel;
using System.Diagnostics;
using Raven.Core.Updates;

namespace Raven.Updater;

internal sealed class UpdaterRuntime : IUpdaterRuntime
{
    public IDisposable AcquireInterlock()
    {
        var mutex = new Mutex(false, SelfUpdateFiles.InterlockName);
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
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new IOException("Cannot locate the updater."))
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = AppContext.BaseDirectory,
        };
        foreach (var argument in options.Arguments()) start.ArgumentList.Add(argument);
        start.ArgumentList.Add("--copy-only");
        using var child = Process.Start(start) ?? throw new IOException("The elevated updater did not start.");
        child.WaitForExit();
        return child.ExitCode;
    }

    public void Relaunch(UpdateOptions options)
    {
        using var process = Process.Start(new ProcessStartInfo(options.ExecutablePath)
        {
            UseShellExecute = true,
            WorkingDirectory = options.TargetDirectory,
        }) ?? throw new IOException("Raven did not restart.");
    }

    private sealed class MutexLease(Mutex mutex) : IDisposable
    {
        public void Dispose() { mutex.ReleaseMutex(); mutex.Dispose(); }
    }
}
