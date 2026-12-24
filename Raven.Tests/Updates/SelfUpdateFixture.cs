namespace Raven.Tests.Updates;

public sealed class SelfUpdateFixture : IDisposable
{
    private readonly List<string> _junctions = [];
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "raven-m6-" + Guid.NewGuid().ToString("N"));
    public SelfUpdateFixture() => Directory.CreateDirectory(Root);
    public string DirectoryPath(string name)
    {
        var path = Path.Combine(Root, name);
        Directory.CreateDirectory(path);
        return path;
    }
    public string Junction(string name, string target)
    {
        var path = Path.Combine(Root, name);
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { "/c", "mklink", "/J", path, target }) start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, output + error);
        _junctions.Add(path);
        return path;
    }

    public void Dispose()
    {
        foreach (var junction in _junctions) Directory.Delete(junction);
        Directory.Delete(Root, recursive: true);
    }
}
