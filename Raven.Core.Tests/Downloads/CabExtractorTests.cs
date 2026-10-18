using System.Diagnostics;
using Raven.Core.Downloads;

namespace Raven.Core.Tests.Downloads;

public sealed class CabExtractorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("raven-cab-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void ExpandIsStartedFromTheSystemDirectory_NotFoundThroughTheSearchPath()
    {
        Assert.True(Path.IsPathRooted(CabExtractor.ExpandPath));
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "expand.exe"), CabExtractor.ExpandPath);
        Assert.True(File.Exists(CabExtractor.ExpandPath));
    }

    [Fact]
    public async Task ACancelKillsTheToolProcess()
    {
        var pidFile = Path.Combine(_dir, "pid.txt");
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        using var cts = new CancellationTokenSource();

        var run = CabExtractor.RunToolAsync(
            powershell,
            $"-NoProfile -Command \"Set-Content -LiteralPath '{pidFile}' -Value $PID; Start-Sleep -Seconds 60\"",
            cts.Token
        );

        var pid = await WaitForPidAsync(pidFile);
        try
        {
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

            using var process = Process.GetProcessById(pid);
            Assert.True(process.WaitForExit(TimeSpan.FromSeconds(10)), "the tool process was left running");
        }
        catch (ArgumentException)
        {
            // GetProcessById: the process is already gone, which is what we want.
        }
        finally
        {
            try
            {
                Process.GetProcessById(pid).Kill(entireProcessTree: true);
            }
            catch (ArgumentException)
            {
            }
        }
    }

    [Fact]
    public async Task AFileThatIsNotACab_FailsWithATypedException()
    {
        var notCab = Path.Combine(_dir, "not.cab");
        await File.WriteAllTextAsync(notCab, "this is not a cabinet", TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<CabExtractionException>(() =>
            CabExtractor.ExtractFileToTempAsync(notCab, "AppxBlockMap.xml", Path.Combine(_dir, "out", "AppxBlockMap.xml"), CancellationToken.None)
        );
    }

    private static async Task<int> WaitForPidAsync(string pidFile)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (int.TryParse((await File.ReadAllTextAsync(pidFile, TestContext.Current.CancellationToken)).Trim(), out var pid))
                    return pid;
            }
            catch (IOException)
            {
            }

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("the tool process never started");
    }
}
