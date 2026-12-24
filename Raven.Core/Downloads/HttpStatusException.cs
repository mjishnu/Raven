using System.Net;
using System.Net.Http.Headers;

namespace Raven.Core.Downloads;

/// <summary>A server answered a download request with an error status. Keeps <c>Retry-After</c> for the retry delay.</summary>
internal sealed class HttpStatusException(HttpStatusCode statusCode, RetryConditionHeaderValue? retryAfter)
    : HttpRequestException($"The server answered {(int)statusCode} ({statusCode}).", null, statusCode)
{
    public RetryConditionHeaderValue? RetryAfter { get; } = retryAfter;

    public static void ThrowIfNotSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new HttpStatusException(response.StatusCode, response.Headers.RetryAfter);
    }
}
