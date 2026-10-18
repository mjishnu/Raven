using System.Diagnostics;

namespace Raven.Core.Downloads;

public static class CabExtractor
{
    // Started by full path: a bare name is searched for in the app folder and the current directory first.
    internal static readonly string ExpandPath = Path.Combine(Environment.SystemDirectory, "expand.exe");

    public static async Task<string> ExtractFileToTempAsync(
        string cabPath,
        string fileNameInCab,
        string destinationPath,
        CancellationToken token
    )
    {
        if (!File.Exists(cabPath))
            throw new FileNotFoundException("CAB not found", cabPath);

        var destDir = Path.GetDirectoryName(destinationPath);
        if (string.IsNullOrWhiteSpace(destDir))
            throw new ArgumentException("Destination directory is invalid.", nameof(destinationPath));
        Directory.CreateDirectory(destDir);

        // Use -R to ignore internal directory structure and always write to the specified directory.
        // Use -F: to select the file.
        var (exitCode, output) = await RunToolAsync(
            ExpandPath,
            $"-R \"{cabPath}\" -F:{fileNameInCab} \"{destDir}\"",
            token
        ).ConfigureAwait(false);

        if (exitCode != 0)
            throw new CabExtractionException($"CAB extraction failed (exit {exitCode}): {output}", exitCode);

        // expand.exe writes to destDir (and may preserve subfolders). Find the extracted file.
        var found = Directory.EnumerateFiles(destDir, fileNameInCab, SearchOption.AllDirectories).FirstOrDefault();
        if (found is null)
            throw new CabExtractionException($"{fileNameInCab} not found after CAB extraction.");

        if (!string.Equals(found, destinationPath, StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(destinationPath))
                File.Delete(destinationPath);
            File.Move(found, destinationPath);
        }

        return destinationPath;
    }

    /// <summary>Runs a console tool to completion and returns its exit code and error text; a cancel kills it.</summary>
    internal static async Task<(int ExitCode, string Output)> RunToolAsync(
        string fileName,
        string arguments,
        CancellationToken token
    )
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var p = Process.Start(psi) ?? throw new CabExtractionException($"Failed to start {fileName}");

        // Read both streams while it runs so a full pipe can't stall it.
        var stdout = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = p.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await p.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                p.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It exited on its own just now.
            }

            throw;
        }

        var error = await stderr.ConfigureAwait(false);
        var output = await stdout.ConfigureAwait(false);
        return (p.ExitCode, string.IsNullOrWhiteSpace(error) ? output.Trim() : error.Trim());
    }
}
