using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Windows.System;

namespace Raven.Core.Platform;

/// <summary>Opens things the way the shell does: a folder or file, the Developer settings page, an elevated copy of Raven.</summary>
public sealed class ShellLauncher(ILogger<ShellLauncher> logger)
{
    /// <summary>Opens a file or folder with its default handler, working in its own folder. Throws when it can't be started.</summary>
    public void Open(string path)
    {
        var workingDirectory = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        Process.Start(new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = true,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
        });
    }

    /// <summary>Windows Settings → For developers, where sideloading and Developer Mode are switched on.</summary>
    public async Task OpenDeveloperSettingsAsync() => await Launcher.LaunchUriAsync(new Uri("ms-settings:developers"));

    /// <summary>
    /// Starts an elevated copy of this app with <paramref name="args"/> and asks it to wait for this process to exit.
    /// Returns false when the user declines the prompt or it can't be started.
    /// </summary>
    public bool TryRelaunchAsAdministrator(IReadOnlyList<string> args)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                return false;

            using var process = Process.Start(CreateElevatedStartInfo(exePath, args, Environment.ProcessId));
            return true;
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "The elevated relaunch did not start");
            return false;
        }
    }

    internal static ProcessStartInfo CreateElevatedStartInfo(string executable, IReadOnlyList<string> args, int processId)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas" };
        for (var index = 0; index < args.Count; index++)
        {
            // A previous updater/elevation launch may have left its own parent in the arguments.
            if (args[index] == "--wait-for-pid")
            {
                if (index + 1 < args.Count && int.TryParse(args[index + 1], out _))
                    index++;
                continue;
            }
            start.ArgumentList.Add(args[index]);
        }
        start.ArgumentList.Add("--wait-for-pid");
        start.ArgumentList.Add(processId.ToString(CultureInfo.InvariantCulture));
        return start;
    }
}
