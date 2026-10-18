using System.Net;
using System.Net.Http.Headers;
using Raven.Core.Downloads;

namespace Raven.Core.Tests.Downloads;

public class FileFetcherTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 18, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Max = TimeSpan.FromSeconds(30);

    private static HttpStatusException Unavailable(RetryConditionHeaderValue? retryAfter) =>
        new(HttpStatusCode.ServiceUnavailable, retryAfter);

    [Fact]
    public void RetryAfterSeconds_IsUsedAsTheDelay()
    {
        var delay = FileFetcher.RetryDelay(Unavailable(new RetryConditionHeaderValue(TimeSpan.FromSeconds(3))), attempt: 1, Max, Now);

        Assert.Equal(TimeSpan.FromSeconds(3), delay);
    }

    [Fact]
    public void RetryAfterDate_IsMeasuredFromNow()
    {
        var delay = FileFetcher.RetryDelay(Unavailable(new RetryConditionHeaderValue(Now.AddSeconds(5))), attempt: 1, Max, Now);

        Assert.Equal(TimeSpan.FromSeconds(5), delay);
    }

    [Fact]
    public void RetryAfter_IsCappedAtTheMaximumBackoff()
    {
        var delay = FileFetcher.RetryDelay(Unavailable(new RetryConditionHeaderValue(TimeSpan.FromMinutes(5))), attempt: 1, Max, Now);

        Assert.Equal(Max, delay);
    }

    [Theory]
    [InlineData(1, 1000)]
    [InlineData(3, 4000)]
    [InlineData(10, 30_000)] // capped
    public void WithoutRetryAfter_TheDelayGrowsExponentially_WithUpToHalfASecondOfJitter(int attempt, int baseMs)
    {
        foreach (var error in new Exception[] { Unavailable(null), new IOException("dropped") })
        {
            var delay = FileFetcher.RetryDelay(error, attempt, Max, Now);

            Assert.InRange(delay.TotalMilliseconds, baseMs, baseMs + 499);
        }
    }

    [Fact]
    public void ARetryAfterInThePast_FallsBackToTheBackoff()
    {
        var delay = FileFetcher.RetryDelay(Unavailable(new RetryConditionHeaderValue(Now.AddSeconds(-5))), attempt: 1, Max, Now);

        Assert.InRange(delay.TotalMilliseconds, 1000, 1499);
    }
}
