using Microsoft.Extensions.Logging;
using Raven.Core.Platform;

namespace Raven.Core.Installation;

/// <summary>Creates Start Menu and desktop shortcuts to an app's executable (shell COM).</summary>
public sealed class ShortcutService(ILogger<ShortcutService> logger)
{
    /// <summary>Failures are logged and ignored: the install itself already succeeded.</summary>
    public void Create(string appName, string exePath, bool startMenu, bool desktop)
    {
        var workingDir = Path.GetDirectoryName(exePath) ?? string.Empty;

        if (startMenu)
            CreateOne(Environment.GetFolderPath(Environment.SpecialFolder.Programs), appName, exePath, workingDir, "Start Menu");

        if (desktop)
            CreateOne(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), appName, exePath, workingDir, "Desktop");
    }

    private void CreateOne(string targetFolder, string appName, string exePath, string workingDir, string locationName)
    {
        if (string.IsNullOrEmpty(targetFolder) || !Directory.Exists(targetFolder))
            return;

        var shortcutPath = FreeShortcutPath(targetFolder, appName);

        try
        {
            var shortcut = (IShellLinkW)ShellInterop.CreateComObject(ShellInterop.CLSID_ShellLink);
            try
            {
                shortcut.SetPath(exePath);
                shortcut.SetWorkingDirectory(workingDir);
                shortcut.SetDescription(appName);
                ((IPersistFile)shortcut).Save(shortcutPath, fRemember: 1);
            }
            finally
            {
                ShellInterop.Release(shortcut);
            }

            logger.LogInformation("Custom install: created {Location} shortcut at {Path}", locationName, shortcutPath);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Custom install: {Location} shortcut creation failed (ignored)", locationName);
        }
    }

    /// <summary>"Name.lnk", or "Name (1).lnk", "Name (2).lnk"… when that is taken.</summary>
    internal static string FreeShortcutPath(string folder, string appName)
    {
        var cleanName = string.Join("_", appName.Split(Path.GetInvalidFileNameChars())).Trim();
        var safeAppName = string.IsNullOrEmpty(cleanName) ? "App" : cleanName;

        var path = Path.Combine(folder, $"{safeAppName}.lnk");
        for (var counter = 1; File.Exists(path); counter++)
            path = Path.Combine(folder, $"{safeAppName} ({counter}).lnk");
        return path;
    }
}
