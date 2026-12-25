using Raven.Core.Packages;
using StoreListings.Library;
using Version = StoreListings.Library.Version;
using UnpackagedInstaller = (string InstallerUrl, string FileName, string InstallerSwitches, string Version, string InstallerSha256, string architecture, string locale);

namespace Raven.Tests.Downloads;

public sealed class VersionSelectionResolverTests
{
    [Theory]
    [InlineData("x86", new[] { "x86", "neutral" })]
    [InlineData("x64", new[] { "x86", "x64", "neutral" })]
    [InlineData("arm64", new[] { "x86", "x64", "arm64", "neutral" })]
    public void PackagedVersions_ListTheNewestRunnableVersionFirst(string arch, string[] expected)
    {
        var result = DownloadUrlResolver.GetPackagedVersions(PackagedContext(arch,
            MainUpdate("x86", "9.0.0.0"), MainUpdate("neutral", "0.5.0.0"),
            MainUpdate("x64", "2.0.0.0"), MainUpdate("arm64", "1.0.0.0")));

        Assert.Null(result.Failure);
        Assert.Equal(expected, result.Versions.Select(v => v.Architecture));
    }

    [Theory]
    [InlineData("x86", "x86")]
    [InlineData("x64", "x64")]
    [InlineData("arm64", "x64")]
    public void PackagedVersions_ShowEachVersionOnce_UsingSettingsAndFallbacks(string preference, string olderArch)
    {
        var preferred = MainUpdate(preference, "3.0.0.0");
        var alternative = MainUpdate(preference, "3.0.0.0");
        var context = PackagedContext(preference, preferred, alternative,
            MainUpdate("arm64", "3.0.0.0"), MainUpdate("x64", "3.0.0.0"),
            MainUpdate("x86", "3.0.0.0"), MainUpdate("neutral", "3.0.0.0"),
            MainUpdate("x86", "2.0.0.0"), MainUpdate("x64", "2.0.0.0"),
            MainUpdate("neutral", "2.0.0.0"));

        var result = DownloadUrlResolver.GetPackagedVersions(context);

        Assert.Equal(["3.0.0.0", "2.0.0.0"], result.Versions.Select(target => target.Version));
        Assert.Equal(preferred.UpdateID, result.Versions[0].Id);
        Assert.Equal(olderArch, result.Versions[1].Architecture);
    }

    [Fact]
    public void PackagedVersions_OlderVersionPrefersNativeOverAnEqualNeutralBuild()
    {
        var latest = MainUpdate("neutral", "3.0.0.0");
        var older = MainUpdate("x64", "2.0.0.0");
        var result = DownloadUrlResolver.GetPackagedVersions(
            PackagedContext("x64", older, MainUpdate("neutral", "2.0.0.0"), latest));

        Assert.Equal([latest.UpdateID, older.UpdateID], result.Versions.Select(target => target.Id));
    }

    [Fact]
    public async Task PackagedVersions_LatestKeepsTheExactAutomaticBuild_WhenItsVersionAlsoHasAFallback()
    {
        var latest = Bundle("3.0.0.0", "x64,arm64");
        var older = MainUpdate("x64", "2.0.0.0");
        var context = PackagedContext("x64", older, MainUpdate("x86", "3.0.0.0"), latest);

        var versions = DownloadUrlResolver.GetPackagedVersions(context).Versions;
        var automatic = await DownloadUrlResolver.ResolvePackagedAsync(context, false, null,
            (update, dependencies) => Task.FromResult<FileEntry?>(Entry(update, dependencies)));

        Assert.Equal([latest.UpdateID, older.UpdateID], versions.Select(target => target.Id));
        Assert.Equal(versions[0].FileName, automatic.Entry?.FileName);
    }

    [Theory]
    [InlineData("x86")]
    [InlineData("x64")]
    [InlineData("arm64")]
    public void UnpackagedVersions_ShowEachVersionOnce_KeepingPreferredArtifact(string preference)
    {
        var preferred = Installer(preference, "3.0.0.0");
        var alternative = preferred;
        alternative.FileName = "alternative.exe";
        var context = UnpackagedContext(preference, preferred, alternative,
            Installer("arm64", "3.0.0.0"), Installer("x64", "3.0.0.0"),
            Installer("x86", "3.0.0.0"), Installer("neutral", "3.0.0.0"),
            Installer("x86", "2.0.0.0"), Installer("x64", "4.0.0.0", "ko-kr"));

        var result = DownloadUrlResolver.GetUnpackagedVersions(context);

        Assert.Equal(["3.0.0.0", "2.0.0.0"], result.Versions.Select(target => target.Version));
        Assert.Equal(preference, result.Versions[0].Architecture);
        Assert.Equal(preferred.FileName, result.Versions[0].FileName);
        Assert.Equal("x86", result.Versions[1].Architecture);
    }

    [Fact]
    public void PackagedVersions_StrictlyNewerNeutralIsLatest_AndDuplicateIdsAreDropped()
    {
        var native = MainUpdate("x64", "2.0.0.0");
        var neutral = MainUpdate("neutral", "3.0.0.0");
        var result = DownloadUrlResolver.GetPackagedVersions(PackagedContext("x64", native, neutral, native));

        Assert.Equal([neutral.UpdateID, native.UpdateID], result.Versions.Select(v => v.Id));
        Assert.Equal(neutral.FileName, result.Versions[0].FileName);
        Assert.Equal("3.0.0.0", result.Versions[0].Version);
        Assert.Null(result.Versions[0].ArchRid);
    }

    [Fact]
    public async Task ExactPackagedTarget_SelectsItsArchitectureSibling_AndFreshMetadata()
    {
        var native = MainUpdate("x64");
        var selected = MainUpdate("x86");
        selected.RevisionNumber = "42";
        selected.Digest = "fresh-digest";
        var seen = new List<FE3Handler.SyncUpdatesResponse.Update>();

        var result = await DownloadUrlResolver.ResolvePackagedAsync(
            PackagedContext("x64", native, selected), false, Target(selected),
            (update, dependencies) =>
            {
                seen.Add(update);
                return Task.FromResult<FileEntry?>(Entry(update, dependencies));
            });

        Assert.Equal(selected.FileName, result.Entry?.FileName);
        Assert.Same(selected, Assert.Single(seen));
        Assert.Equal("42", seen[0].RevisionNumber);
        Assert.Equal("fresh-digest", seen[0].Digest);
    }

    [Fact]
    public async Task MissingPackagedTarget_NeverFetchesAnotherBuild()
    {
        var fetches = 0;
        var result = await DownloadUrlResolver.ResolvePackagedAsync(
            PackagedContext("x64", MainUpdate("x64")), false,
            new("missing-id", "1.0.0.0", "x64", "missing.msix"),
            (update, dependencies) =>
            {
                fetches++;
                return Task.FromResult<FileEntry?>(Entry(update, dependencies));
            });

        Assert.Equal(DownloadUrlFailureReason.SelectedVersionUnavailable, result.Failure);
        Assert.Null(result.Entry);
        Assert.Equal(0, fetches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactPackagedUrlFailure_NeverFallsThrough(bool dependencyFails)
    {
        var selected = MainUpdate("x64");
        var fallback = MainUpdate("x86");
        var dependency = MainUpdate("x64");
        dependency.IsFramework = true;
        dependency.PackageIdentityName = "Framework";
        var context = PackagedContext("x64", selected, fallback);
        context.SyncResponse.Updates = [selected, fallback, dependency];
        context.SyncResponse.Bundles =
        [
            new() { UpdateID = "bundle", PackageIds = [selected.UpdateID], DependencyIds = [dependency.UpdateID] },
        ];
        var seen = new List<string>();

        var result = await DownloadUrlResolver.ResolvePackagedAsync(
            context, false, Target(selected),
            (update, dependencies) =>
            {
                seen.Add(update.UpdateID);
                return Task.FromResult<FileEntry?>(
                    (dependencyFails ? update == dependency : update == selected) ? null : Entry(update, dependencies));
            });

        Assert.Equal(DownloadUrlFailureReason.DownloadInfoUnavailable, result.Failure);
        Assert.Null(result.Entry);
        Assert.DoesNotContain(fallback.UpdateID, seen);
        Assert.Equal(dependencyFails ? [dependency.UpdateID] : [dependency.UpdateID, selected.UpdateID], seen);
    }

    [Theory]
    [InlineData("x64", "x86", false, "x86")]
    [InlineData("x64", "x86,x64", false, "x64")]
    [InlineData("x86", "x86,x64", false, "x86")]
    [InlineData("arm64", "x86,x64", false, "x64")]
    [InlineData("x64", "neutral", false, "x64")]
    [InlineData("x64", "", false, "x64")]
    [InlineData("x64", "x86", true, "x64,x86")]
    public async Task BundleDependencies_FollowTheBundledAppArchitecture(
        string selectedArch, string bundled, bool bypass, string expected)
    {
        var main = Bundle("1.0.0.0", bundled);
        var frameworks = "arm64,x64,x86".Split(',').Select(arch =>
        {
            var framework = MainUpdate(arch);
            framework.IsFramework = true;
            framework.PackageIdentityName = "Framework";
            return framework;
        }).ToArray();
        var context = PackagedContext(selectedArch, main);
        context.SyncResponse.Updates = [main, .. frameworks];
        context.SyncResponse.Bundles =
        [
            new() { UpdateID = "bundle", PackageIds = [main.UpdateID], DependencyIds = [.. frameworks.Select(f => f.UpdateID)] },
        ];

        var result = await DownloadUrlResolver.ResolvePackagedAsync(
            context, bypass, null,
            (update, dependencies) => Task.FromResult<FileEntry?>(Entry(update, dependencies)));

        Assert.Equal(expected.Split(','), result.Entry!.Dependencies.Select(d => ArchSelection.ParseArchString(d.FileName, true)));
    }

    [Theory]
    [InlineData("x64", "x86,x64", "x64")]
    [InlineData("x64", "x86", "x86")]
    [InlineData("x64", "arm", null)]
    [InlineData("x86", "x86,x64", "x86")]
    [InlineData("x86", "x64", null)]
    public void BundledApp_FollowsTheHost(string host, string bundled, string? expected) =>
        Assert.Equal(expected, Fe3CatalogClient.GetAppArch(Bundle("1.0.0.0", bundled), host));

    [Fact]
    public async Task BundleWithNoRunnableApp_IsSkippedForAnOlderOneThatRuns()
    {
        var armOnly = Bundle("2.0.0.0", "arm");
        var runnable = Bundle("1.0.0.0", "arm,x64,x86");
        var context = PackagedContext("x64", armOnly, runnable);

        var result = await DownloadUrlResolver.ResolvePackagedAsync(
            context, false, null, (update, dependencies) => Task.FromResult<FileEntry?>(Entry(update, dependencies)));

        Assert.Equal(runnable.FileName, result.Entry?.FileName);
        Assert.Equal([runnable.UpdateID], DownloadUrlResolver.GetPackagedVersions(context).Versions.Select(v => v.Id));
    }

    [Fact]
    public async Task OnlyUnrunnableBundles_AreIncompatibleWithoutAnyDownloadRequest()
    {
        var fetches = 0;
        var context = PackagedContext("x86", Bundle("1.0.0.0", "x64,arm64"));

        var result = await DownloadUrlResolver.ResolvePackagedAsync(context, false, null, (update, dependencies) =>
        {
            fetches++;
            return Task.FromResult<FileEntry?>(Entry(update, dependencies));
        });

        Assert.Equal(DownloadUrlFailureReason.ArchitectureIncompatible, result.Failure);
        Assert.Equal(DownloadUrlFailureReason.ArchitectureIncompatible, DownloadUrlResolver.GetPackagedVersions(context).Failure);
        Assert.Equal(0, fetches);
    }

    [Fact]
    public async Task AutomaticPackagedResolution_StillFallsThroughOnUrlFailure()
    {
        var native = MainUpdate("x64");
        var fallback = MainUpdate("x86");
        var result = await DownloadUrlResolver.ResolvePackagedAsync(
            PackagedContext("x64", native, fallback), false, null,
            (update, dependencies) => Task.FromResult<FileEntry?>(update == native ? null : Entry(update, dependencies)));

        Assert.Equal(fallback.FileName, result.Entry?.FileName);
        Assert.Null(result.Failure);
    }

    [Fact]
    public async Task AutomaticPackagedResolution_NeverFallsBackToAnOlderVersion()
    {
        var newest = MainUpdate("neutral", "1.4.31.0");
        var older = MainUpdate("neutral", "1.4.30.0");
        var seen = new List<string>();

        var result = await DownloadUrlResolver.ResolvePackagedAsync(
            PackagedContext("x64", newest, older), false, null,
            (update, dependencies) =>
            {
                seen.Add(update.UpdateID);
                return Task.FromResult<FileEntry?>(update == newest ? null : Entry(update, dependencies));
            });

        Assert.Equal(DownloadUrlFailureReason.DownloadInfoUnavailable, result.Failure);
        Assert.Null(result.Entry);
        Assert.Equal([newest.UpdateID], seen);
    }

    [Theory]
    [InlineData("x86", new[] { "x86", "neutral" })]
    [InlineData("x64", new[] { "x64", "x86", "neutral" })]
    [InlineData("arm64", new[] { "arm64", "x64", "x86", "neutral" })]
    public void UnpackagedVersions_KeepCompatibleLocaleFilteredOrder(string arch, string[] expected)
    {
        var native = Installer("arm64", "1.0.0.0");
        var x64 = Installer("x64", "2.0.0.0");
        var x86 = Installer("x86", "9.0.0.0");
        var neutral = Installer("neutral", "0.5.0.0");
        var otherLocale = Installer("x64", "10.0.0.0", "ko-kr");
        var result = DownloadUrlResolver.GetUnpackagedVersions(
            UnpackagedContext(arch, x86, neutral, x64, native, otherLocale, x64));

        Assert.Equal(expected, result.Versions.Select(v => v.Architecture));
        Assert.DoesNotContain(result.Versions, v => v.FileName == otherLocale.FileName);
        Assert.Equal(result.Versions.Count, result.Versions.Select(v => v.Id).Distinct().Count());
    }

    [Fact]
    public void ExactUnpackagedTarget_StillResolvesAfterPreferredLocaleIsAdded()
    {
        var fallback = Installer("x86", "1.0.0.0", "en-us");
        var preferred = Installer("x64", "2.0.0.0", "ko-kr");
        var context = Assert.IsType<Fe3CatalogClient.UnpackagedSelectionContext>(
            Fe3CatalogClient.CreateUnpackagedSelectionContext([fallback, preferred], "x64", Lang.ko, Market.KR).Value);
        var target = new PackageVersionTarget(
            "1.0.0.0|x86|en-us|App_en-us_x86.exe", "1.0.0.0", "x86", fallback.FileName);

        var result = DownloadUrlResolver.ResolveUnpackaged(context, target);

        Assert.Equal(fallback.FileName, result.Entry?.FileName);
        Assert.Equal(fallback.InstallerUrl, result.Entry?.Url);
        Assert.Equal(fallback.InstallerSha256, result.Entry?.Sha256);
        Assert.Equal(preferred.FileName, DownloadUrlResolver.ResolveUnpackaged(context, null).Entry?.FileName);
    }

    [Fact]
    public void ExactUnpackagedTarget_StillResolvesWhenNewPreferredLocaleIsIncompatible()
    {
        var fallback = Installer("x86", "1.0.0.0", "en-us");
        var incompatible = Installer("arm64", "2.0.0.0", "ko-kr");
        var context = Assert.IsType<Fe3CatalogClient.UnpackagedSelectionContext>(
            Fe3CatalogClient.CreateUnpackagedSelectionContext([fallback, incompatible], "x64", Lang.ko, Market.KR).Value);
        var target = new PackageVersionTarget(
            "1.0.0.0|x86|en-us|App_en-us_x86.exe", "1.0.0.0", "x86", fallback.FileName);

        Assert.Equal(fallback.FileName, DownloadUrlResolver.ResolveUnpackaged(context, target).Entry?.FileName);
        var automatic = DownloadUrlResolver.ResolveUnpackaged(context, null);
        Assert.Null(automatic.Failure);
        Assert.Equal(fallback.FileName, automatic.Entry?.FileName);
    }

    [Theory]
    [InlineData(Market.IN, "en-in")]
    [InlineData(Market.US, "en-us")]
    public void AcrobatStyleManifest_UsesCompatibleEnglishBuild_WhenExactLocaleIsArm64Only(Market market, string locale)
    {
        var compatible = Installer("x64", "26.002.22031", "en");
        var incompatible = Installer("arm64", "26.002.22031", locale);
        var context = Assert.IsType<Fe3CatalogClient.UnpackagedSelectionContext>(
            Fe3CatalogClient.CreateUnpackagedSelectionContext([incompatible, compatible], "x64", Lang.en, market).Value);

        var automatic = DownloadUrlResolver.ResolveUnpackaged(context, null);
        var versions = DownloadUrlResolver.GetUnpackagedVersions(context);
        var target = Assert.Single(versions.Versions);

        Assert.Null(automatic.Failure);
        Assert.Null(versions.Failure);
        Assert.Equal("x64", target.Architecture);
        Assert.Equal(compatible.FileName, target.FileName);
        Assert.Equal(compatible.InstallerUrl, automatic.Entry?.Url);
        Assert.Equal(compatible.InstallerUrl, DownloadUrlResolver.ResolveUnpackaged(context, target).Entry?.Url);
        Assert.Equal(2, context.Installers.Count);
    }

    [Theory]
    [InlineData("x64")]
    [InlineData("x86")]
    public void UnpackagedLocalePreference_StillPrefersExactLocaleAmongCompatibleBuilds(string architecture)
    {
        var exact = Installer(architecture, "1.0.0.0", "en-in");
        var generic = Installer("x64", "1.0.0.0", "en");
        var context = Assert.IsType<Fe3CatalogClient.UnpackagedSelectionContext>(
            Fe3CatalogClient.CreateUnpackagedSelectionContext([generic, exact], "x64", Lang.en, Market.IN).Value);

        var result = DownloadUrlResolver.ResolveUnpackaged(context, null);

        Assert.Null(result.Failure);
        Assert.Equal(exact.FileName, result.Entry?.FileName);
    }

    [Fact]
    public void UnpackagedManifest_WithNoCompatibleArchitectureStillFails()
    {
        var context = Assert.IsType<Fe3CatalogClient.UnpackagedSelectionContext>(
            Fe3CatalogClient.CreateUnpackagedSelectionContext(
                [Installer("arm64", locale: "en-in"), Installer("arm64", locale: "en")],
                "x64", Lang.en, Market.IN).Value);

        Assert.Equal(DownloadUrlFailureReason.ArchitectureIncompatible,
            DownloadUrlResolver.ResolveUnpackaged(context, null).Failure);
        Assert.Equal(DownloadUrlFailureReason.ArchitectureIncompatible,
            DownloadUrlResolver.GetUnpackagedVersions(context).Failure);
    }

    [Fact]
    public void MissingUnpackagedTarget_FailsWithoutUsingAutomaticChoice()
    {
        var result = DownloadUrlResolver.ResolveUnpackaged(
            UnpackagedContext("x64", Installer("x64")),
            new("missing", "1.0.0.0", "x64", "missing.exe"));

        Assert.Equal(DownloadUrlFailureReason.SelectedVersionUnavailable, result.Failure);
        Assert.Null(result.Entry);
    }

    [Fact]
    public void ExactUnpackagedTarget_WithMissingUrl_Fails()
    {
        var selected = Installer("x86");
        selected.InstallerUrl = "";
        var context = UnpackagedContext("x64", Installer("x64"), selected);
        var target = new PackageVersionTarget("1.0.0.0|x86|en-us|App_en-us_x86.exe", "1.0.0.0", "x86", selected.FileName);

        var result = DownloadUrlResolver.ResolveUnpackaged(context, target);

        Assert.Equal(DownloadUrlFailureReason.DownloadInfoUnavailable, result.Failure);
        Assert.Null(result.Entry);
    }

    private static Fe3CatalogClient.PackagedSelectionContext PackagedContext(
        string arch, params FE3Handler.SyncUpdatesResponse.Update[] candidates)
    {
        var cookie = new FE3Handler.Cookie { CookieData = "cookie", Expiration = "" };
        return new(candidates, FE3OSArch.AMD64, Version.Parse("10.0.26100.0", null), arch, arch,
            new() { Updates = candidates, Bundles = [], NewCookie = cookie }, StoreRing.Retail);
    }

    private static Fe3CatalogClient.UnpackagedSelectionContext UnpackagedContext(
        string arch, params UnpackagedInstaller[] installers) =>
        Assert.IsType<Fe3CatalogClient.UnpackagedSelectionContext>(
            Fe3CatalogClient.CreateUnpackagedSelectionContext(installers, arch, Lang.en, Market.US).Value);

    private static FE3Handler.SyncUpdatesResponse.Update MainUpdate(string arch, string version = "1.0.0.0") => new()
    {
        FileName = $"App_{version}_{arch}__publisher.msix",
        UpdateID = Guid.NewGuid().ToString(),
        RevisionNumber = "1",
        Digest = "digest",
        PackageIdentityName = "App",
        Version = Version.Parse(version, null),
        IsFramework = false,
        TargetPlatforms = [],
    };

    private static FE3Handler.SyncUpdatesResponse.Update Bundle(string version, string bundledArchs)
    {
        var bundle = MainUpdate("neutral", version);
        bundle.BundledPackages = bundledArchs.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(arch => $"App_{version}_{arch}__publisher").ToList();
        return bundle;
    }

    private static PackageVersionTarget Target(FE3Handler.SyncUpdatesResponse.Update update) =>
        new(update.UpdateID, update.Version.ToString(), ArchSelection.ParseArchString(update.FileName, true), update.FileName);

    private static FileEntry Entry(FE3Handler.SyncUpdatesResponse.Update update, IReadOnlyList<FileEntry> dependencies) =>
        new(update.FileName, "https://example.test/" + update.UpdateID, dependencies);

    private static UnpackagedInstaller Installer(string arch, string version = "1.0.0.0", string locale = "en-us") =>
        ("https://example.test/" + locale + "/" + arch, $"App_{locale}_{arch}.exe", "", version, "hash-" + arch, arch, locale);
}
