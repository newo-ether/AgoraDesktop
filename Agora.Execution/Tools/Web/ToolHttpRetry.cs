using System.Net;

namespace Agora.Execution;

// Read-only catalog and search requests share the same bounded transient retry policy.
// Do not apply this loop to tools/call: an interrupted response can hide a successful mutation.
internal static class ToolHttpRetry
{
    private sealed class Failure(HttpStatusCode code, TimeSpan? retryAfter)
        : HttpRequestException($"HTTP {(int)code}", null, code)
    {
        public TimeSpan? RetryAfter { get; } = retryAfter;
    }

    internal static Exception Status(HttpResponseMessage response) =>
        new Failure(response.StatusCode, response.Headers.RetryAfter?.Delta ??
            (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow));

    internal static bool Transient(Exception error) => error switch
    {
        SearchFailure failure => failure.Retryable,
        HttpRequestException { InnerException: InvalidDataException { Message: WebTransport.PublicAddressRequired } } => false,
        HttpRequestException { StatusCode: { } code } => (int)code is 408 or 429 or 500 or 502 or 503 or 504,
        HttpRequestException request => request.HttpRequestError != HttpRequestError.SecureConnectionError,
        TimeoutException or OperationCanceledException or EndOfStreamException => true,
        IOException io => io.GetType() == typeof(IOException) || io is HttpIOException,
        _ => false
    };

    internal static Task DelayAsync(Exception error, CancellationToken token)
    {
        double delay = (error as Failure)?.RetryAfter?.TotalSeconds ?? 0;
        return Task.Delay(TimeSpan.FromSeconds(Math.Clamp(delay, 5, 60)), token);
    }
}
