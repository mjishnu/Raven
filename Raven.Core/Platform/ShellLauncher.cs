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

            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas",
                Arguments = ElevatedRelaunchArguments(args, Environment.ProcessId),
            });
            return true;
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "The elevated relaunch did not start");
            return false;
        }
    }

    internal static string ElevatedRelaunchArguments(IReadOnlyList<string> args, int processId) =>
        string.Join(' ', args.Concat(["--wait-for-pid", processId.ToString(CultureInfo.InvariantCulture)]).Select(QuoteArg));

    internal static string QuoteArg(string arg)
    {
        if (string.IsNullOrEmpty(arg))
            return "\"\"";

        if (arg.Contains(' ') || arg.Contains('"'))
            return "\"" + arg.Replace("\"", "\\\"") + "\"";

        return arg;
    }
}
