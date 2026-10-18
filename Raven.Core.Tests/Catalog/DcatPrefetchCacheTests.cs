using StoreListings.Library;

namespace Raven.Core.Tests.Catalog;

/// <summary>A clock tests move by hand.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 10, 18, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}

public class DcatPrefetchCacheTests
{
    private readonly ManualTimeProvider _time = new();
    private readonly DcatPrefetchCache _cache;

    public DcatPrefetchCacheTests() => _cache = new DcatPrefetchCache(_time);

    [Fact]
    public void ACachedCatalog_IsReusedForFiveMinutes_ForTheSameProductAndLocale()
    {
        IReadOnlyList<DCATPackage> packages = [Updates.UpdateDetectorTests.Catalog("1.0.0.0")];
        _cache.Store("9NTEST", Market.US, Lang.en, packages);

        _time.Now += TimeSpan.FromMinutes(4);
        Assert.Same(packages, _cache.TryGet("9ntest", Market.US, Lang.en));
        Assert.Null(_cache.TryGet("9NTEST", Market.GB, Lang.en));
    }

    [Fact]
    public void ACachedCatalog_ExpiresAfterFiveMinutes()
    {
        _cache.Store("9NOTHER", Market.US, Lang.en, [Updates.UpdateDetectorTests.Catalog("1.0.0.0")]);

        _time.Now += TimeSpan.FromMinutes(5);

        Assert.Null(_cache.TryGet("9NOTHER", Market.US, Lang.en));
    }

    [Fact]
    public void EachCache_KeepsItsOwnEntry()
    {
        IReadOnlyList<DCATPackage> packages = [Updates.UpdateDetectorTests.Catalog("1.0.0.0")];
        _cache.Store("9NTEST", Market.US, Lang.en, packages);

        Assert.Null(new DcatPrefetchCache(_time).TryGet("9NTEST", Market.US, Lang.en));
    }
}
