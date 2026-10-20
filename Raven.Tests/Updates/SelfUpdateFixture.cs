namespace Raven.Tests.Updates;

public sealed class SelfUpdateFixture : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "raven-m6-" + Guid.NewGuid().ToString("N"));
    public SelfUpdateFixture() => Directory.CreateDirectory(Root);
    public string DirectoryPath(string name)
    {
        var path = Path.Combine(Root, name);
        Directory.CreateDirectory(path);
        return path;
    }
    public void Dispose() => Directory.Delete(Root, recursive: true);
}
