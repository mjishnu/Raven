using System.Diagnostics;
using System.Globalization;
using Raven.Core.Platform;
using Serilog;
using Serilog.Events;

namespace Raven.Hosting;

public static class RavenLogging
{
    private static bool IsInstallLogEvent(LogEvent logEvent)
    {
        if (!logEvent.Properties.TryGetValue("SourceContext", out var sourceContextValue))
            return false;

        if (sourceContextValue is not ScalarValue { Value: string sourceContext })
            return false;

        return sourceContext.Equals("Raven.Core.Installation", StringComparison.Ordinal)
            || sourceContext.StartsWith("Raven.Core.Installation.", StringComparison.Ordinal);
    }

    public static void Configure(LoggerConfiguration loggerConfiguration, RavenPaths paths, string mode)
    {
        const string outputTemplate =
            "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3}] [{Mode} {ProcessId}] {SourceContext} {Message:lj}{NewLine}{Exception}--------------------------------------------------------------------------------{NewLine}";

        loggerConfiguration
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("Mode", mode)
            .Enrich.WithProperty("ProcessId", Environment.ProcessId);

        try
        {
            paths.EnsureLogDirectory();

            loggerConfiguration
                .WriteTo.File(
                    paths.RuntimeLogFile,
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 5,
                    shared: true,
                    outputTemplate: outputTemplate,
                    formatProvider: CultureInfo.CurrentCulture
                )
                .WriteTo.Logger(lc =>
                    lc.Filter
                        .ByIncludingOnly(IsInstallLogEvent)
                        .WriteTo.File(
                            paths.InstallLogFile,
                            rollingInterval: RollingInterval.Day,
                            retainedFileCountLimit: 5,
                            shared: true,
                            outputTemplate: outputTemplate,
                            formatProvider: CultureInfo.CurrentCulture
                        )
                )
                .WriteTo.Logger(lc =>
                    lc.Filter
                        .ByIncludingOnly(e =>
                            e.Level >= LogEventLevel.Error && !IsInstallLogEvent(e)
                        )
                        .WriteTo.File(
                            paths.CrashLogFile,
                            rollingInterval: RollingInterval.Day,
                            retainedFileCountLimit: 5,
                            shared: true,
                            outputTemplate: outputTemplate,
                            formatProvider: CultureInfo.CurrentCulture
                        )
                );
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] File logging unavailable: {ex}");
        }
    }

}
