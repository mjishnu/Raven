using Raven.Core.AutoUpdate;

namespace Raven.Tests.AutoUpdate;

public sealed class AutoUpdateHandoverStoreTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "raven-handover-" + Guid.NewGuid().ToString("N"));
    private readonly RavenPaths _paths;
    private readonly FakeTimeProvider _time = new(Start);
    private readonly AutoUpdateHandoverStore _store;

    public AutoUpdateHandoverStoreTests()
    {
        _paths = new RavenPaths(_root, Path.Combine(_root, "Temp"));
        _store = new AutoUpdateHandoverStore(_paths, _time);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private static AutoUpdateHandover Handover() => new(
        Start,
        [new AvailableUpdate("P2_pfn", "P2", "App P2", null, "Contoso", "1.0.0.0", "2.0.0.0", "rev", false, "arm64")],
        ["App P1"],
        ["App P0"],
        ["App P3"],
        3,
        ["P1"]);

    [Fact]
    public async Task Take_ReturnsAndDeletes()
    {
        await _store.SaveAsync(Handover());
        _time.Advance(TimeSpan.FromMinutes(59));

        var taken = await _store.TakeAsync();

        Assert.NotNull(taken);
        Assert.Equal(Start, taken.CreatedAt);
        var remaining = Assert.Single(taken.Remaining);
        Assert.Equal(Handover().Remaining[0], remaining);
        Assert.Equal(["App P1"], taken.Updated);
        Assert.Equal(["App P0"], taken.Failed);
        Assert.Equal(["App P3"], taken.Cancelled);
        Assert.Equal(3, taken.UncheckedCount);
        Assert.Equal(["P1"], taken.UpdatedProductIds);
        Assert.False(File.Exists(_paths.AutoUpdateHandoverFile));
        Assert.Null(await _store.TakeAsync());
    }

    [Fact]
    public async Task Take_IgnoresOlderThanOneHour_AndDeletes()
    {
        await _store.SaveAsync(Handover());
        _time.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));

        Assert.Null(await _store.TakeAsync());
        Assert.False(File.Exists(_paths.AutoUpdateHandoverFile));
    }

    [Fact]
    public async Task Take_CorruptFile_ReturnsNull()
    {
        Directory.CreateDirectory(_paths.ApplicationDataDirectory);
        await File.WriteAllTextAsync(_paths.AutoUpdateHandoverFile, "{not json", TestContext.Current.CancellationToken);

        Assert.Null(await _store.TakeAsync());
        Assert.False(File.Exists(_paths.AutoUpdateHandoverFile));
    }

    [Fact]
    public async Task Take_NullRemainingEntry_ReturnsNull()
    {
        Directory.CreateDirectory(_paths.ApplicationDataDirectory);
        await File.WriteAllTextAsync(_paths.AutoUpdateHandoverFile, """
            {"CreatedAt":"2026-11-01T12:00:00+00:00","Remaining":[null],"Updated":[],"Failed":[],"Cancelled":[],"UncheckedCount":0,"UpdatedProductIds":[]}
            """, TestContext.Current.CancellationToken);

        Assert.Null(await _store.TakeAsync());
        Assert.False(File.Exists(_paths.AutoUpdateHandoverFile));
    }

    [Fact]
    public async Task Save_ReplacesAnEarlierHandoverAndLeavesNoTempFile()
    {
        await _store.SaveAsync(Handover() with { UncheckedCount = 1 });
        await _store.SaveAsync(Handover());

        Assert.Equal(3, (await _store.TakeAsync())!.UncheckedCount);
        Assert.Equal([], Directory.GetFiles(_paths.ApplicationDataDirectory));
    }

    /// <summary>A clock the test moves by hand.</summary>
    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
