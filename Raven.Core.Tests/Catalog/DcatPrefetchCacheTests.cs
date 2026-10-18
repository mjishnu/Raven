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

    [Fact]
    public void ACachedCatalog_IsReusedForFiveMinutes_ForTheSameProductAndLocale()
    {
        IReadOnlyList<DCATPackage> packages = [Updates.UpdateDetectorTests.Catalog("1.0.0.0")];
        DcatPrefetchCache.Store("9NTEST", Market.US, Lang.en, packages, _time);

        _time.Now += TimeSpan.FromMinutes(4);
        Assert.Same(packages, DcatPrefetchCache.TryGet("9ntest", Market.US, Lang.en, _time));
        Assert.Null(DcatPrefetchCache.TryGet("9NTEST", Market.GB, Lang.en, _time));
    }

    [Fact]
    public void ACachedCatalog_ExpiresAfterFiveMinutes()
    {
        DcatPrefetchCache.Store("9NOTHER", Market.US, Lang.en, [Updates.UpdateDetectorTests.Catalog("1.0.0.0")], _time);

        _time.Now += TimeSpan.FromMinutes(5);

        Assert.Null(DcatPrefetchCache.TryGet("9NOTHER", Market.US, Lang.en, _time));
    }
}
