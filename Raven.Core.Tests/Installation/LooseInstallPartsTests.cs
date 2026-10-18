using Raven.Core.Installation;

namespace Raven.Core.Tests.Installation;

public sealed class LooseInstallPartsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("raven-loose-parts-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void ATakenShortcutName_GetsACounter()
    {
        File.WriteAllText(Path.Combine(_dir, "Contoso App.lnk"), "");
        File.WriteAllText(Path.Combine(_dir, "Contoso App (1).lnk"), "");

        Assert.Equal(Path.Combine(_dir, "Contoso App (2).lnk"), ShortcutService.FreeShortcutPath(_dir, "Contoso App"));
    }

    [Fact]
    public void AnAppNameWithInvalidCharacters_IsCleanedForTheShortcut()
    {
        Assert.Equal(Path.Combine(_dir, "A_B.lnk"), ShortcutService.FreeShortcutPath(_dir, "A:B"));
        Assert.Equal(Path.Combine(_dir, "App.lnk"), ShortcutService.FreeShortcutPath(_dir, " "));
    }

    [Fact]
    public void TheExecutable_IsTheOneTheManifestNames_WhenItExists()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "bin"));
        File.WriteAllText(Path.Combine(_dir, "bin", "App.exe"), "");
        var manifest = "<Package xmlns=\"urn:x\"><Applications><Application Id=\"A\" Executable=\"bin/App.exe\" /></Applications></Package>";

        Assert.Equal(Path.Combine(_dir, "bin", "App.exe"), LooseAppRegistrar.FindExecutable(_dir, manifest));
        Assert.Null(LooseAppRegistrar.FindExecutable(_dir, manifest.Replace("bin/App.exe", "bin/Other.exe")));
        Assert.Null(LooseAppRegistrar.FindExecutable(_dir, "<Package xmlns=\"urn:x\" />"));
    }
}
