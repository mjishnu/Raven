namespace Raven.Core.Downloads;

public sealed class DownloadedFile
{
    public string Path { get; set; } = string.Empty;
    public string? Hash { get; set; }
    public bool IsMainPackage { get; set; }
}
