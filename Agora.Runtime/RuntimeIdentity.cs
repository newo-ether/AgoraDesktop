namespace Agora.Runtime;

public enum RunStatus { Active, Stopping, Completed, Stopped, Failed }
public enum RunEndReason { ModelCompleted, UserStopped, ProcessRecovered, ProviderError }

public sealed record RuntimeRunIdentity
{
    public string ConversationId { get; }
    public long OwnerToken { get; }
    public string? RunId { get; }
    public int Pass { get; }

    public RuntimeRunIdentity(string conversationId, long ownerToken, string? runId = null, int pass = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ownerToken);
        if (runId is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentOutOfRangeException.ThrowIfNegative(pass);
        ConversationId = conversationId;
        OwnerToken = ownerToken;
        RunId = runId;
        Pass = pass;
    }
}

public sealed record RunEffectIdentity
{
    public string ConversationId { get; }
    public long OwnerToken { get; }
    public string RunId { get; }
    public int Pass { get; }
    public string EffectId { get; }

    public RunEffectIdentity(string conversationId, long ownerToken, string runId, int pass, string effectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ownerToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentOutOfRangeException.ThrowIfNegative(pass);
        ArgumentException.ThrowIfNullOrWhiteSpace(effectId);
        ConversationId = conversationId;
        OwnerToken = ownerToken;
        RunId = runId;
        Pass = pass;
        EffectId = effectId;
    }

    public RuntimeRunIdentity RunIdentity() => new(ConversationId, OwnerToken, RunId, Pass);
}

// One explicitly admitted owner's live durable snapshot, never a reconstructed execution.
public sealed record RunRecoverySnapshot
{
    public string ConversationId { get; }
    public string RunId { get; }
    public int Pass { get; }
    public RunStatus Status { get; }

    public RunRecoverySnapshot(string conversationId, string runId, int pass, RunStatus status)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentOutOfRangeException.ThrowIfNegative(pass);
        if (status is not (RunStatus.Active or RunStatus.Stopping))
            throw new ArgumentOutOfRangeException(nameof(status), "Recovery requires a live Run.");
        ConversationId = conversationId;
        RunId = runId;
        Pass = pass;
        Status = status;
    }
}
