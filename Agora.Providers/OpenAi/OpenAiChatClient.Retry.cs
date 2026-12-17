using System.Runtime.CompilerServices;

namespace Agora.Providers;

public sealed partial class OpenAiChatClient
{
    internal Func<TimeSpan, CancellationToken, Task> RetryWait { get; set; } = Task.Delay;

    public IAsyncEnumerable<ProviderStreamEvent> StreamWithRetryAsync(
        Func<CancellationToken, Task<OpenAiChatRequest>> compile, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(compile);
        OpenAiChatRequest? current = null;
        return ObserveAsync(RetryAttemptsAsync(async ct => current = await compile(ct).ConfigureAwait(false), token),
            () => current, token);
    }

    private async IAsyncEnumerable<ProviderStreamEvent> RetryAttemptsAsync(
        Func<CancellationToken, Task<OpenAiChatRequest>> compile,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(compile);
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var request = await compile(token).ConfigureAwait(false);
            bool hasOutput = false;
            ProviderFailure? retryable = null;
            await foreach (var item in StreamAttemptAsync(request, token).ConfigureAwait(false))
            {
                hasOutput |= item switch
                {
                    ProviderStreamEvent.TextDelta text => !string.IsNullOrWhiteSpace(text.Text),
                    ProviderStreamEvent.ThoughtDelta thought => !string.IsNullOrWhiteSpace(thought.Text),
                    ProviderStreamEvent.ToolCallUpdate or ProviderStreamEvent.ToolCallsReady or ProviderStreamEvent.HostedTool or ProviderStreamEvent.ProtocolItem => true,
                    _ => false
                };
                if (item is ProviderStreamEvent.Failed failed && attempt < ProviderRetryPolicy.MaximumRetries &&
                    ProviderRetryPolicy.CanRetry(failed.Failure, hasOutput)) retryable = failed.Failure;
                else yield return item;
            }
            if (retryable is null) yield break;
            var delay = ProviderRetryPolicy.Delay(attempt + 1);
            yield return new ProviderStreamEvent.Retrying(attempt + 1, ProviderRetryPolicy.MaximumRetries, delay);
            await RetryWait(delay, token).ConfigureAwait(false);
        }
    }
}
