using System.Runtime.InteropServices;

namespace Raven.Core.Installation;

public sealed record InstallFailureInfo
{
    public string ExceptionType { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public int HResult { get; init; }
    public int InnerHResult { get; init; }
    public int? ExtendedHResult { get; init; }

    public Exception ToException() => ExceptionType switch
            {
                nameof(COMException) => new COMException(Message, HResult),
                nameof(UnauthorizedAccessException) => new UnauthorizedAccessException(Message),
                nameof(PackageDeploymentException) => new PackageDeploymentException(
                    InnerHResult,
                    ExtendedHResult,
                    Message,
                    new COMException(Message, InnerHResult)
                ),
                nameof(InvalidOperationException) when InnerHResult != 0 =>
                    new InvalidOperationException(Message, new COMException(Message, InnerHResult)),
                nameof(InvalidOperationException) => new InvalidOperationException(Message),
                _ => new Exception(Message) { HResult = HResult },
            };
}
