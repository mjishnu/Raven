using Raven.Core.Platform;
using Raven.Hosting;
using Serilog;

namespace Raven.Tests.AppAdapters;

public class RavenLoggingTests
{
    [Fact]
    public void FilesKeepTheirFiltersAndIncludeTheMode()
    {
        var root = Path.Combine(Path.GetTempPath(), "raven-logging-" + Guid.NewGuid().ToString("N"));
        var paths = new RavenPaths(root, root);
        try
        {
            var configuration = new LoggerConfiguration();
            RavenLogging.Configure(configuration, paths, "UI");
            using (var logger = configuration.CreateLogger())
            {
                logger.Information("runtime marker");
                logger.ForContext("SourceContext", "Raven.Installation.Test").Error("install marker");
                logger.ForContext("SourceContext", "Raven.Test").Error("crash marker");
            }

            var runtime = File.ReadAllText(Assert.Single(Directory.GetFiles(paths.LogDirectory, "runtime-*.log")));
            var install = File.ReadAllText(Assert.Single(Directory.GetFiles(paths.LogDirectory, "install-*.log")));
            var crash = File.ReadAllText(Assert.Single(Directory.GetFiles(paths.LogDirectory, "crash-*.log")));
            Assert.Contains("[UI]", runtime, StringComparison.Ordinal);
            Assert.Contains("runtime marker", runtime, StringComparison.Ordinal);
            Assert.Contains("install marker", install, StringComparison.Ordinal);
            Assert.DoesNotContain("crash marker", install, StringComparison.Ordinal);
            Assert.Contains("crash marker", crash, StringComparison.Ordinal);
            Assert.DoesNotContain("install marker", crash, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
