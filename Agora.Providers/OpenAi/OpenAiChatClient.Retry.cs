using System.Runtime.CompilerServices;

namespace Agora.Providers;

public sealed partial class OpenAiChatClient
{
    internal Func<TimeSpan, CancellationToken, Task> RetryWait { get; set; } = Task.Delay;

    public IAsyncEnumerable<ProviderStreamEvent> StreamWithRetryAsync(
        Func<CancellationToken, Task<OpenAiChatRequest>> compile, CancellationToken token = default,
        Func<CancellationToken, Task<bool>>? reauthorize = null)
    {
        ArgumentNullException.ThrowIfNull(compile);
        OpenAiChatRequest? current = null;
        return ObserveAsync(RetryAttemptsAsync(async ct => current = await compile(ct).ConfigureAwait(false), reauthorize, token),
            () => current, token);
    }

    private async IAsyncEnumerable<ProviderStreamEvent> RetryAttemptsAsync(
        Func<CancellationToken, Task<OpenAiChatRequest>> compile,
        Func<CancellationToken, Task<bool>>? reauthorize,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(compile);
        bool reauthorized = false;
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var request = await compile(token).ConfigureAwait(false);
            bool hasOutput = false;
            ProviderFailure? retryable = null;
            ProviderFailure? unauthorized = null;
            await foreach (var item in StreamAttemptAsync(request, token).ConfigureAwait(false))
            {
                hasOutput |= item switch
                {
                    ProviderStreamEvent.TextDelta text => !string.IsNullOrWhiteSpace(text.Text),
                    ProviderStreamEvent.ThoughtDelta thought => !string.IsNullOrWhiteSpace(thought.Text),
                    ProviderStreamEvent.ToolCallUpdate or ProviderStreamEvent.ToolCallsReady or ProviderStreamEvent.HostedTool or ProviderStreamEvent.ProtocolItem => true,
                    _ => false
                };
                if (item is ProviderStreamEvent.Failed failed && !hasOutput && failed.Failure.HttpStatus == 401 &&
                    !reauthorized && reauthorize is not null)
                {
                    unauthorized = failed.Failure;
                }
                else if (item is ProviderStreamEvent.Failed failedRetry && attempt < ProviderRetryPolicy.MaximumRetries &&
                    ProviderRetryPolicy.CanRetry(failedRetry.Failure, hasOutput, request.RetryRateLimit))
                {
                    retryable = failedRetry.Failure;
                }
                else yield return item;
            }
            if (unauthorized is not null && reauthorize is not null)
            {
                reauthorized = true;
                if (await reauthorize(token).ConfigureAwait(false))
                {
                    attempt--;
                    continue;
                }
                yield return new ProviderStreamEvent.Failed(unauthorized);
                yield break;
            }
            if (retryable is null) yield break;
            var delay = ProviderRetryPolicy.Delay(attempt + 1);
            if (retryable.RetryAfter is { } minimum && minimum > delay) delay = minimum;
            token.ThrowIfCancellationRequested();
            yield return new ProviderStreamEvent.Retrying(attempt + 1, ProviderRetryPolicy.MaximumRetries, delay)
                { Failure = retryable };
            // Task.Delay has a per-wait limit. Preserve a larger server minimum and cancellation.
            while (delay > TimeSpan.Zero)
            {
                token.ThrowIfCancellationRequested();
                var chunk = delay.TotalMilliseconds > int.MaxValue ? TimeSpan.FromMilliseconds(int.MaxValue) : delay;
                await RetryWait(chunk, token).ConfigureAwait(false);
                delay -= chunk;
            }
        }
    }
}
