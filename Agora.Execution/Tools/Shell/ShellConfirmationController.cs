namespace Agora.Execution;

public sealed record ShellConfirmation(long Id, string ConversationId, string Server, string Summary)
{
    internal ShellApprovalTool? ApprovalTool { get; init; }
    public bool FromAutomation { get; init; }
}

// One process-scoped confirmation owner; no UI callback can answer a newer request.
public sealed class ShellConfirmationController
{
    private readonly SemaphoreSlim prompts = new(1, 1);
    private readonly object gate = new();
    private readonly HashSet<string> trusted = new(StringComparer.Ordinal);
    private readonly Func<bool> enabled;
    private readonly TimeSpan timeout;
    private ShellConfirmation? pending;
    private TaskCompletionSource<(bool Allow, bool Trust)>? answer;
    private long sequence;
    public event Action? Changed;
    public ShellConfirmation? Pending { get { lock (gate) return pending; } }

    public ShellConfirmationController(Func<bool> enabled, TimeSpan? timeout = null)
    {
        this.enabled = enabled ?? throw new ArgumentNullException(nameof(enabled));
        this.timeout = timeout ?? TimeSpan.FromMinutes(5);
        if (this.timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    public Task<bool> ConfirmAsync(string conversationId, string server, string summary, CancellationToken token, string? trustKey = null) =>
        ConfirmAsync(conversationId, server, summary, token, trustKey, null);

    internal async Task<bool> ConfirmAsync(string conversationId, string server, string summary, CancellationToken token,
        string? trustKey, ShellApprovalTool? preview, bool automation = false)
    {
        token.ThrowIfCancellationRequested();
        lock (gate) if (!enabled() || trusted.Contains(trustKey ?? server)) return true;
        await prompts.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Task<(bool Allow, bool Trust)> response;
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (!enabled() || trusted.Contains(trustKey ?? server)) return true;
                pending = new ShellConfirmation(checked(++sequence), conversationId, server, summary)
                    { ApprovalTool = preview, FromAutomation = automation };
                answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
                response = answer.Task;
            }
            Notify();
            try
            {
                var result = await response.WaitAsync(timeout, token).ConfigureAwait(false);
                lock (gate) if (result.Allow && result.Trust) trusted.Add(trustKey ?? server);
                return result.Allow;
            }
            catch (TimeoutException) { return false; }
            finally
            {
                lock (gate) { pending = null; answer = null; }
                Notify();
            }
        }
        finally { prompts.Release(); }
    }

    public bool Resolve(long id, bool allow, bool trustServer = false)
    {
        lock (gate)
        {
            if (pending?.Id != id || answer is null || answer.Task.IsCompleted) return false;
            return answer.TrySetResult((allow, trustServer));
        }
    }

    private void Notify()
    {
        foreach (var listener in Changed?.GetInvocationList() ?? [])
            try { ((Action)listener)(); } catch { /* Observers cannot decide command admission. */ }
    }
}
