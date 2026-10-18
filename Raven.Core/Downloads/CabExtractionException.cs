namespace Raven.Core.Downloads;

/// <summary>expand.exe failed to extract a file from a CAB. The message is plain English.</summary>
public sealed class CabExtractionException(string message, int exitCode = 0) : Exception(message)
{
    /// <summary>The tool's exit code, or 0 when it never ran or didn't produce the file.</summary>
    public int ExitCode { get; } = exitCode;
}
