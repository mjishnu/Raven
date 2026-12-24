using System.Runtime.InteropServices;
using Raven.Core.Jobs;

namespace Raven.Core.Installation;

/// <summary>A stored package-job failure, including the stage needed to repeat the right action.</summary>
public sealed record InstallFailureInfo
{
    public PackageJobStage Stage { get; init; }
    public string ExceptionType { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public int HResult { get; init; }
    public int InnerHResult { get; init; }
    public int? ExtendedHResult { get; init; }

    public static InstallFailureInfo FromException(Exception error, PackageJobStage stage) => new()
    {
        Stage = stage,
        ExceptionType = error.GetType().Name,
        Message = error.Message,
        HResult = error.HResult,
        InnerHResult = error switch
        {
            PackageDeploymentException pde => pde.OuterHResult,
            InvalidOperationException { InnerException: COMException inner } => inner.HResult,
            _ => 0,
        },
        ExtendedHResult = (error as PackageDeploymentException)?.ExtendedHResult,
    };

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
