namespace Raven.Tests.Architecture;

/// <summary>Guards Core with exact assembly identities, including SDK projections.</summary>
public class CoreDependencyTests
{
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "StoreListings.Library",
        "Microsoft.Extensions.DependencyInjection.Abstractions",
        "Microsoft.Extensions.Logging.Abstractions",
        "Microsoft.Extensions.Options",
        "Microsoft.Win32.Primitives",
        "Microsoft.Win32.Registry",
        "Microsoft.Windows.SDK.NET",
        "System.Collections",
        "System.ComponentModel",
        "System.Diagnostics.Process",
        "System.IO.Compression",
        "System.IO.Compression.ZipFile",
        "System.IO.Pipes", // The self-updater transfers proxy secrets through authenticated local pipes.
        "System.Linq",
        "System.Memory",
        "System.Net.Http",
        "System.Net.Primitives",
        "System.Net.WebProxy", // Shared proxy configuration recreates the helper's HTTP transport.
        "System.Runtime",
        "System.Runtime.InteropServices",
        "System.Security.AccessControl", // Machine-wide updater coordination uses explicit Windows ACLs.
        "System.Security.Cryptography",
        "System.Security.Principal.Windows",
        "System.Text.Encoding.Extensions",
        "System.Text.Encodings.Web",
        "System.Text.Json",
        "System.Text.RegularExpressions",
        "System.Threading",
        "System.Threading.AccessControl", // Synchronization-only probes work across users and elevation.
        "System.Threading.Channels",
        "System.Threading.Tasks.Parallel", // Background app updates use bounded parallel jobs.
        "System.Xml.XDocument",
        "System.Xml.ReaderWriter", // XmlException distinguishes broken delta metadata from ordinary I/O.
        "WinRT.Runtime",
    };

    private static List<string> ReferencedAssemblies() =>
        typeof(Raven.Core.CoreAssembly).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

    [Fact]
    public void ReferenceListIsInspected() =>
        Assert.Contains("StoreListings.Library", ReferencedAssemblies());

    [Fact]
    public void CoreReferencesOnlyAllowedAssemblies()
    {
        var unexpected = ReferencedAssemblies().Where(name => !Allowed.Contains(name)).Order().ToList();
        Assert.True(unexpected.Count == 0, "Unexpected Core references: " + string.Join(", ", unexpected));
    }
}
