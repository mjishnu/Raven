using System.IO.Compression;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.Installation;
using Raven.Core.Platform;

namespace Raven.Tests.Installation;

public sealed class ManifestReferenceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("raven-manifest-refs-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Manifest(string executable) => new XDocument(
        new XElement("Package", new XElement("Identity", new XAttribute("Name", "Contoso.App")),
            new XElement("Applications", new XElement("Application",
                new XAttribute("Id", "App"), new XAttribute("Executable", executable))))).ToString();

    private string Zip(string name, params (string Name, byte[] Contents)[] entries)
    {
        var path = Path.Combine(_dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entry, contents) in entries)
        {
            using var stream = zip.CreateEntry(entry).Open();
            stream.Write(contents);
        }
        return path;
    }

    private string AppPackage(string name, string executable = "App.exe") => Zip(name,
        ("AppxManifest.xml", System.Text.Encoding.UTF8.GetBytes(Manifest(executable))),
        ("App.exe", "contained"u8.ToArray()));

    [Theory]
    [InlineData("../outside.exe")]
    [InlineData("..\\outside.exe")]
    [InlineData("absolute")]
    [InlineData("../app-sibling/outside.exe")]
    public void ExecutableReferenceCannotEscapeAppFolder(string reference)
    {
        var app = Directory.CreateDirectory(Path.Combine(_dir, "app")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(_dir, "app-sibling")).FullName;
        var outside = Path.Combine(_dir, "outside.exe");
        File.WriteAllText(outside, "external");
        File.WriteAllText(Path.Combine(sibling, "outside.exe"), "external sibling");
        Assert.Null(LooseAppRegistrar.FindExecutable(app, Manifest(reference == "absolute" ? outside : reference)));
        Assert.Equal("external", File.ReadAllText(outside));
    }

    [Fact]
    public async Task UnregisteredInstallRejectsExternalExecutableBeforePlacement()
    {
        var outside = Path.Combine(_dir, "outside.exe");
        File.WriteAllText(outside, "external");
        var package = AppPackage("bad.msix", outside);
        var target = Directory.CreateDirectory(Path.Combine(_dir, "apps")).FullName;
        var deployer = new PackageDeployer(NullLogger<PackageDeployer>.Instance);
        var installer = new CustomAppPackageInstaller(new PackageExtractor(NullLogger<PackageExtractor>.Instance),
            new LooseAppRegistrar(deployer), new ShortcutService(NullLogger<ShortcutService>.Instance),
            new RavenPaths(Path.Combine(_dir, "data"), Path.Combine(_dir, "temp")),
            NullLogger<CustomAppPackageInstaller>.Instance);

        var error = await Assert.ThrowsAsync<CustomInstallException>(() => installer.InstallAsync(
            new(package, target, "x64", SkipRegistration: true), new Sync<int>(_ => { }),
            TestContext.Current.CancellationToken));

        Assert.Equal(CustomInstallError.ExecutableNotFound, error.Reason);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        Assert.Equal("external", File.ReadAllText(outside));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task BundleRejectsExternalApplicationOrResourcePackage(bool absolute, bool resource)
    {
        var external = AppPackage("external.appx");
        var reference = absolute ? external : "../../external.appx";
        var main = AppPackage("main.appx");
        var references = resource
            ? new[] { ("application", "main.appx"), ("resource", reference) }
            : new[] { ("application", reference) };
        var xml = BundleManifest(references);
        var entries = new List<(string, byte[])> { ("AppxMetadata/AppxBundleManifest.xml", System.Text.Encoding.UTF8.GetBytes(xml)) };
        if (resource) entries.Add(("main.appx", File.ReadAllBytes(main)));
        var bundle = Zip("external.msixbundle", [.. entries]);
        var extractor = new PackageExtractor(NullLogger<PackageExtractor>.Instance);

        var error = await Assert.ThrowsAsync<CustomInstallException>(() => extractor.ExtractAsync(
            bundle, Path.Combine(_dir, "work"), "x64", TestContext.Current.CancellationToken));

        Assert.Equal(CustomInstallError.Generic, error.Reason);
        Assert.True(File.Exists(external));
    }

    [Fact]
    public async Task BundleStillExtractsContainedNestedApplicationAndResource()
    {
        var main = AppPackage("main.appx");
        var resource = Zip("resource.appx", ("Assets/resource.txt", "resource"u8.ToArray()));
        var xml = BundleManifest([("application", "packages/main.appx"), ("resource", "packages/resource.appx")]);
        var bundle = Zip("nested.msixbundle",
            ("AppxMetadata/AppxBundleManifest.xml", System.Text.Encoding.UTF8.GetBytes(xml)),
            ("packages/main.appx", File.ReadAllBytes(main)), ("packages/resource.appx", File.ReadAllBytes(resource)));
        var extracted = await new PackageExtractor(NullLogger<PackageExtractor>.Instance).ExtractAsync(
            bundle, Path.Combine(_dir, "work"), "x64", TestContext.Current.CancellationToken);
        Assert.Equal("contained", File.ReadAllText(Path.Combine(extracted, "App.exe")));
        Assert.Equal("resource", File.ReadAllText(Path.Combine(extracted, "Assets", "resource.txt")));
    }

    private static string BundleManifest(IEnumerable<(string Type, string File)> packages) => new XDocument(
        new XElement("Bundle", new XElement("Packages", packages.Select(p => new XElement("Package",
            new XAttribute("Type", p.Type), new XAttribute("FileName", p.File),
            new XAttribute("Architecture", "x64"), new XAttribute("Version", "1.0.0.0")))))).ToString();
}
