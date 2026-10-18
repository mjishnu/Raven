namespace Raven.Core.Tests.Architecture;

/// <summary>Guards the rule that Raven.Core never depends on UI assemblies or the app.</summary>
public class CoreDependencyTests
{
    private static readonly string[] Forbidden =
        ["Microsoft.WinUI", "Microsoft.UI", "Microsoft.WindowsAppRuntime", "Microsoft.Windows.SDK.NET.Ref.Xaml", "Raven"];

    private static List<string> ReferencedAssemblies() =>
        typeof(Raven.Core.CoreAssembly).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

    [Fact]
    public void ReferenceListIsInspected() =>
        Assert.Contains("StoreListings.Library", ReferencedAssemblies());

    [Fact]
    public void CoreDoesNotReferenceUiAssembliesOrTheApp() =>
        Assert.DoesNotContain(ReferencedAssemblies(), name => Forbidden.Any(f =>
            name.Equals(f, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(f + ".", StringComparison.OrdinalIgnoreCase)));
}
