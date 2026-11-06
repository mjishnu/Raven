using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.Installation;
using Raven.Core.Platform;

namespace Raven.Tests.Installation;

/// <summary>
/// The loose-install flow without registering anything with Windows (unregistered mode, no shortcuts,
/// no dependencies): extraction, bundle architecture choice, folder placement and the typed errors.
/// </summary>
public sealed class CustomAppPackageInstallerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("raven-loose-").FullName;
    private string Target => Path.Combine(_dir, "apps");
    private string Work => Path.Combine(_dir, "tmp", "custom-install");

    public CustomAppPackageInstallerTests() => Directory.CreateDirectory(Target);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Manifest(string displayName = "Contoso App", string? executable = "App.exe") =>
        $"""
        <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
          <Identity Name="Contoso.App" Publisher="CN=Contoso" Version="1.0.0.0" />
          <Properties><DisplayName>{displayName}</DisplayName></Properties>
          <Applications>{(executable is null ? "" : $"<Application Id=\"App\" Executable=\"{executable}\" />")}</Applications>
        </Package>
        """;

    private string Zip(string name, params (string Entry, string Content)[] entries) =>
        Zip(name, [.. entries.Select(e => (e.Entry, Encoding.UTF8.GetBytes(e.Content)))]);

    private string Zip(string name, params (string Entry, byte[] Content)[] entries)
    {
        var path = Path.Combine(_dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entry, content) in entries)
        {
            using var stream = zip.CreateEntry(entry).Open();
            stream.Write(content);
        }

        return path;
    }

    private static string BundleManifest(params (string Type, string File, string Arch)[] packages) =>
        "<Bundle xmlns=\"http://schemas.microsoft.com/appx/2013/bundle\"><Packages>"
        + string.Concat(packages.Select(p =>
            $"<Package Type=\"{p.Type}\" Version=\"1.0.0.0\" FileName=\"{p.File}\" {(p.Arch.Length > 0 ? $"Architecture=\"{p.Arch}\"" : "")} />"))
        + "</Packages></Bundle>";

    private Task InstallAsync(string package, bool removeSignature = false, string archRid = "x64", List<int>? progress = null) =>
        CustomAppInstall.RunAsync(package, Target, removeSignature, skipRegistration: true, archRid, Work, progress);

    [Fact]
    public async Task APackage_IsMovedToAFolderNamedAfterTheApp_WithoutRegistering()
    {
        var package = Zip("app.msix", ("AppxManifest.xml", Manifest()), ("App.exe", "exe"), ("Assets/logo.png", "png"));
        var progress = new List<int>();

        await InstallAsync(package, progress: progress);

        var app = Path.Combine(Target, "Contoso_App");
        Assert.Equal("exe", File.ReadAllText(Path.Combine(app, "App.exe")));
        Assert.True(File.Exists(Path.Combine(app, "Assets", "logo.png")));
        Assert.True(File.Exists(Path.Combine(app, "AppxManifest.xml")));
        Assert.Equal(100, progress[^1]);
        Assert.Equal(progress.Order(), progress);
        Assert.False(Directory.Exists(Work) && Directory.EnumerateFileSystemEntries(Work).Any(), "the scratch folder is cleaned up");
    }

    [Fact]
    public async Task RemoveSignature_DeletesTheSignatureFile()
    {
        var package = Zip("app.msix", ("AppxManifest.xml", Manifest()), ("App.exe", "exe"), ("AppxSignature.p7x", "sig"));

        await InstallAsync(package, removeSignature: true);

        Assert.False(File.Exists(Path.Combine(Target, "Contoso_App", "AppxSignature.p7x")));
    }

    [Fact]
    public async Task ABundle_InstallsTheArchitecturePackage_WithResourcePackagesOverlaid()
    {
        var x64 = Zip("inner-x64.msix", ("AppxManifest.xml", Manifest()), ("App.exe", "x64"), ("Assets/logo.png", "x64-logo"));
        var arm = Zip("inner-arm64.msix", ("AppxManifest.xml", Manifest()), ("App.exe", "arm64"));
        var res = Zip("res-en.msix", ("AppxManifest.xml", "resource manifest"), ("Assets/logo.png", "res-logo"), ("en/strings.txt", "hello"));
        var bundle = Zip(
            "app.msixbundle",
            ("AppxMetadata/AppxBundleManifest.xml", Encoding.UTF8.GetBytes(BundleManifest(("application", "inner-x64.msix", "x64"), ("application", "inner-arm64.msix", "arm64"), ("resource", "res-en.msix", "")))),
            ("inner-x64.msix", File.ReadAllBytes(x64)),
            ("inner-arm64.msix", File.ReadAllBytes(arm)),
            ("res-en.msix", File.ReadAllBytes(res)));

        await InstallAsync(bundle);

        var app = Path.Combine(Target, "Contoso_App");
        Assert.Equal("x64", File.ReadAllText(Path.Combine(app, "App.exe")));
        Assert.Equal("x64-logo", File.ReadAllText(Path.Combine(app, "Assets", "logo.png"))); // never overwritten
        Assert.Equal("hello", File.ReadAllText(Path.Combine(app, "en", "strings.txt")));
        Assert.NotEqual("resource manifest", File.ReadAllText(Path.Combine(app, "AppxManifest.xml")));
    }

    [Fact]
    public async Task EntriesThatEscapeTheFolder_AreSkipped()
    {
        var package = Zip("evil.msix", ("AppxManifest.xml", Manifest()), ("App.exe", "exe"), ("../escaped.txt", "x"));

        await InstallAsync(package);

        Assert.False(File.Exists(Path.Combine(_dir, "escaped.txt")));
        Assert.False(File.Exists(Path.Combine(Work, "escaped.txt")));
    }

    [Fact]
    public async Task AnExistingNonEmptyFolder_IsRefused_WithItsName()
    {
        Directory.CreateDirectory(Path.Combine(Target, "Contoso_App"));
        File.WriteAllText(Path.Combine(Target, "Contoso_App", "keep.txt"), "mine");
        var package = Zip("app.msix", ("AppxManifest.xml", Manifest()), ("App.exe", "exe"));

        var ex = await Assert.ThrowsAsync<CustomInstallException>(() => InstallAsync(package));

        Assert.Equal(CustomInstallError.FolderExists, ex.Reason);
        Assert.Equal("Contoso_App", ex.FolderName);
        Assert.True(File.Exists(Path.Combine(Target, "Contoso_App", "keep.txt")));
    }

    [Fact]
    public async Task AnExistingEmptyFolder_IsReused()
    {
        Directory.CreateDirectory(Path.Combine(Target, "Contoso_App"));
        var package = Zip("app.msix", ("AppxManifest.xml", Manifest()), ("App.exe", "exe"));

        await InstallAsync(package);

        Assert.True(File.Exists(Path.Combine(Target, "Contoso_App", "App.exe")));
    }

    [Fact]
    public async Task APackageWithoutAManifest_FailsWithManifestMissing()
    {
        var package = Zip("app.msix", ("App.exe", "exe"));

        var ex = await Assert.ThrowsAsync<CustomInstallException>(() => InstallAsync(package));

        Assert.Equal(CustomInstallError.ManifestMissing, ex.Reason);
    }

    [Fact]
    public async Task ABundleWithoutAManifest_FailsWithManifestMissing()
    {
        var bundle = Zip("app.msixbundle", ("inner.msix", "x"));

        var ex = await Assert.ThrowsAsync<CustomInstallException>(() => InstallAsync(bundle));

        Assert.Equal(CustomInstallError.ManifestMissing, ex.Reason);
    }

    [Fact]
    public async Task ABundleWithNoPackageForTheArchitecture_FailsWithNoCompatibleArch()
    {
        var bundle = Zip("app.msixbundle", ("AppxMetadata/AppxBundleManifest.xml", BundleManifest(("application", "inner-arm64.msix", "arm64"))), ("inner-arm64.msix", "x"));

        var ex = await Assert.ThrowsAsync<CustomInstallException>(() => InstallAsync(bundle, archRid: "x64"));

        Assert.Equal(CustomInstallError.NoCompatibleArch, ex.Reason);
    }

    [Fact]
    public async Task AManifestWithoutAnExecutable_FailsInUnregisteredMode_WithExecutableNotFound()
    {
        var package = Zip("app.msix", ("AppxManifest.xml", Manifest(executable: "Missing.exe")), ("Other.exe", "exe"));

        var ex = await Assert.ThrowsAsync<CustomInstallException>(() => InstallAsync(package));

        Assert.Equal(CustomInstallError.ExecutableNotFound, ex.Reason);
    }

    [Fact]
    public async Task FailedValidationPreservesExistingEmptyFolderAndAllowsCorrectedRetry()
    {
        var target = Directory.CreateDirectory(Path.Combine(Target, "Contoso_App")).FullName;
        var bad = Zip("bad.msix", ("AppxManifest.xml", Manifest()), ("Other.exe", "other"));
        var good = Zip("good.msix", ("AppxManifest.xml", Manifest()), ("App.exe", "exe"));
        await Assert.ThrowsAsync<CustomInstallException>(() => InstallAsync(bad));
        Assert.True(Directory.Exists(target));
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        await InstallAsync(good);
        Assert.Equal("exe", File.ReadAllText(Path.Combine(target, "App.exe")));
    }

    [Fact]
    public async Task FailureAfterPlacementBeforeRegistrationRemovesOnlyAttemptFiles()
    {
        var package = Zip("app.msix", ("AppxManifest.xml", Manifest()), ("App.exe", "exe"));
        var deployer = new PackageDeployer(NullLogger<PackageDeployer>.Instance);
        var installer = new CustomAppPackageInstaller(new PackageExtractor(NullLogger<PackageExtractor>.Instance),
            new LooseAppRegistrar(deployer), new ShortcutService(NullLogger<ShortcutService>.Instance),
            new RavenPaths(Work + "-data", Path.GetDirectoryName(Work)!), NullLogger<CustomAppPackageInstaller>.Instance);
        await Assert.ThrowsAsync<OperationCanceledException>(() => installer.InstallAsync(
            new(package, Target, "x64", SkipRegistration: true),
            new Sync<int>(p => { if (p == 65) throw new OperationCanceledException(); }),
            TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Target));
        await InstallAsync(package);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegistrationFailureOrCancellationRetainsPotentiallyRegisteredFiles(bool cancelled)
    {
        var package = Zip("registered.msix", ("AppxManifest.xml", Manifest()), ("App.exe", "exe"));
        var deployer = new PackageDeployer(NullLogger<PackageDeployer>.Instance);
        Exception expected = cancelled ? new OperationCanceledException() : new IOException("uncertain registration");
        var submitted = false;
        var registrar = new LooseAppRegistrar(deployer, (folder, _, _) =>
        {
            submitted = true;
            Assert.True(File.Exists(Path.Combine(folder, "AppxManifest.xml")));
            return Task.FromException(expected);
        });
        var installer = new CustomAppPackageInstaller(new PackageExtractor(NullLogger<PackageExtractor>.Instance),
            registrar, new ShortcutService(NullLogger<ShortcutService>.Instance),
            new RavenPaths(Work + "-data", Path.GetDirectoryName(Work)!), NullLogger<CustomAppPackageInstaller>.Instance);
        Assert.Same(expected, await Record.ExceptionAsync(() => installer.InstallAsync(new(package, Target, "x64"),
            new Sync<int>(_ => { }), TestContext.Current.CancellationToken)));
        Assert.True(submitted);
        Assert.Equal("exe", File.ReadAllText(Path.Combine(Target, "Contoso_App", "App.exe")));
        var error = await Assert.ThrowsAsync<CustomInstallException>(() => InstallAsync(package));
        Assert.Equal(CustomInstallError.FolderExists, error.Reason);
    }

    [Fact]
    public void CrossVolumeCopyFailureLeavesFinalFolderUntouchedAndCanRetry()
    {
        var source = Directory.CreateDirectory(Path.Combine(_dir, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "first");
        var locked = Path.Combine(source, "b.txt");
        File.WriteAllText(locked, "second");
        var staging = Path.Combine(Target, ".raven-install-test");
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<IOException>(() => CustomAppPackageInstaller.PlaceStaging(source, staging,
                TestContext.Current.CancellationToken, copyAcrossVolumes: true));
        Assert.False(Directory.Exists(staging));
        Assert.True(File.Exists(Path.Combine(source, "a.txt")));
        Assert.True(File.Exists(locked));
        CustomAppPackageInstaller.PlaceStaging(source, staging, TestContext.Current.CancellationToken, copyAcrossVolumes: true);
        Assert.Equal("first", File.ReadAllText(Path.Combine(staging, "a.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(staging, "b.txt")));
        Assert.False(Directory.Exists(Path.Combine(Target, "Contoso_App")));
    }

    [Fact]
    public async Task CrossVolumeCopyPreservesExtractedEmptyDirectories()
    {
        var package = Zip("empty-folders.msix", ("AppxManifest.xml", Manifest()), ("App.exe", "exe"),
            ("Empty/", ""), ("Nested/Empty/", ""), ("Assets/logo.png", "logo"));
        var source = await new PackageExtractor(NullLogger<PackageExtractor>.Instance).ExtractAsync(
            package, Path.Combine(_dir, "extracted"), "x64", TestContext.Current.CancellationToken);
        var staging = Path.Combine(Target, ".raven-install-empty-folders");
        Assert.True(Directory.Exists(Path.Combine(source, "Empty")));
        Assert.True(Directory.Exists(Path.Combine(source, "Nested", "Empty")));

        CustomAppPackageInstaller.PlaceStaging(source, staging, TestContext.Current.CancellationToken, copyAcrossVolumes: true);

        Assert.True(Directory.Exists(Path.Combine(staging, "Empty")));
        Assert.True(Directory.Exists(Path.Combine(staging, "Nested", "Empty")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(staging, "Nested", "Empty")));
        Assert.Equal("logo", File.ReadAllText(Path.Combine(staging, "Assets", "logo.png")));
        Assert.True(Directory.Exists(source));
    }

    [Fact]
    public void CancelledCrossVolumeCopyOfEmptyDirectoriesLeavesNoStagingFolder()
    {
        var source = Directory.CreateDirectory(Path.Combine(_dir, "empty-source")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "Nested", "Empty"));
        var staging = Path.Combine(Target, ".raven-install-cancelled");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() => CustomAppPackageInstaller.PlaceStaging(
            source, staging, cancellation.Token, copyAcrossVolumes: true));

        Assert.False(Directory.Exists(staging));
        Assert.True(Directory.Exists(Path.Combine(source, "Nested", "Empty")));
    }

    [Fact]
    public void CopyStagingNeverOverwritesAnExistingDirectory()
    {
        var source = Directory.CreateDirectory(Path.Combine(_dir, "source")).FullName;
        var staging = Directory.CreateDirectory(Path.Combine(Target, "owned-by-someone-else")).FullName;
        File.WriteAllText(Path.Combine(staging, "keep"), "mine");
        Assert.Throws<IOException>(() => CustomAppPackageInstaller.PlaceStaging(source, staging,
            TestContext.Current.CancellationToken, copyAcrossVolumes: true));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(staging, "keep")));
    }

    [Fact]
    public async Task AMissingPackageFile_FailsBeforeTouchingAnything()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => InstallAsync(Path.Combine(_dir, "nope.msix")));

        Assert.Empty(Directory.EnumerateFileSystemEntries(Target));
    }
}

/// <summary>Runs a loose install without registering anything, whatever the installer's shape.</summary>
internal static class CustomAppInstall
{
    public static Task RunAsync(string package, string targetParent, bool removeSignature, bool skipRegistration, string archRid, string workDirectory, List<int>? progress)
    {
        var deployer = new PackageDeployer(NullLogger<PackageDeployer>.Instance);
        var installer = new CustomAppPackageInstaller(
            new PackageExtractor(NullLogger<PackageExtractor>.Instance),
            new LooseAppRegistrar(deployer),
            new ShortcutService(NullLogger<ShortcutService>.Instance),
            new RavenPaths(workDirectory + "-data", Path.GetDirectoryName(workDirectory)!),
            NullLogger<CustomAppPackageInstaller>.Instance);

        return installer.InstallAsync(
            new LooseInstallRequest(package, targetParent, archRid, removeSignature, skipRegistration),
            new Sync<int>(p => progress?.Add(p)),
            CancellationToken.None);
    }
}

internal sealed class Sync<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
