using System.Text.Json;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

internal sealed record RemoteInputIdentity(string ClientId, bool Existing);

public sealed record QueuedMessage(string Id, string Text, int AttachmentCount)
{
    internal string? ClientId { get; init; }
    internal bool Removable { get; init; }
}

public sealed record SendReceipt(ExecutionRun? Run, bool Queued)
{
    public string? QueueId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Task<ExecutionRun?>? QueuedVoiceRun { get; internal init; }
}

internal sealed record Guidance(JsonObjectPayload Input, Func<JsonObjectPayload, PreparedGuidance> Build,
    Func<Task<PreparedGuidance?>>? Prepare = null, bool SkipPreparation = false)
{
    internal static string? InputSourceKind(JsonObjectPayload input) =>
        input.Element.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.String
            ? MessageSource.Decode(source.GetString())?.Kind : null;

    internal static string? ClientOf(JsonObjectPayload payload) =>
        payload.Element.TryGetProperty("filoClientId", out var client) && client.ValueKind == JsonValueKind.String
            ? client.GetString() : null;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    // Hidden while its preparation decides whether a compact run is needed, so a normal
    // idle send never flashes through the queue UI before the run starts.
    public bool Preparing { get; set; }
    public bool ManualInput { get; init; }
    public bool Visible => !Preparing && !SkipPreparation;
    public bool VisibleToRemote => Visible && ManualInput;
    public bool CanRecall(Guidance? protectedHead) => VisibleToRemote && Voice == null && !ReferenceEquals(this, protectedHead);
    public VoiceAdmission? Voice { get; init; }
    public string? SourceKind => InputSourceKind(Input);
    public string? RemoteClientId => ClientOf(Input);
    public bool HasSource => SourceKind is not null;
    public bool IsAgentInput => SourceKind == MessageSource.SubagentKind;
    public string? ChildId { get; init; }
    public string? ResultId { get; init; }
    public QueuedMessage Preview(bool removable = false)
    {
        var input = Input.Element;
        int count = input.TryGetProperty("images", out var images) ? images.GetArrayLength() : 0;
        if (input.TryGetProperty("attachmentMeta", out var metadata))
        {
            using var document = JsonDocument.Parse(metadata.GetString()!);
            int items = document.RootElement.GetProperty("items").GetArrayLength();
            if (items > 0) count = items;
        }
        return new(Id, input.GetProperty("text").GetString() ?? "", count) { ClientId = RemoteClientId, Removable = removable };
    }
}

public sealed partial class ConversationRuntime
{
    // The UI sees only unclaimed manual input. Never expose a worker, path or hidden continuation.
    public event Action? QueueChanged;
    private void SyncQueuedMedia(DraftConsumption? draft = null) =>
        store.SetQueuedMedia(ConversationId, guidance.Concat(ownedRun?.ClaimedGuidance ?? []).Select(entry => entry.Input), draft);
    private void NotifyQueue(DraftConsumption? draft = null)
    {
        SyncQueuedMedia(draft);
        // Subscribers own only their projections. A detached view cannot
        // interrupt another view or roll back an admitted queue entry.
        foreach (var observer in Delegate.EnumerateInvocationList(QueueChanged))
        {
            try { observer(); }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceWarning("Queue observer failed ({0})", error.GetType().Name);
            }
        }
    }

    public Task<QueuedMessage[]> ReadQueueAsync() => InvokeAsync(() =>
        guidance.Where(item => item.Visible).Select(item => item.Preview()).ToArray());

    internal Task<QueuedMessage[]> ReadManualQueueAsync() => InvokeAsync(() =>
        guidance.Where(item => item.VisibleToRemote)
            .Select(item => item.Preview(item.CanRecall(ProtectedHead))).ToArray());

    // A queued item stays visible as it enters preparation. Protect the exact
    // owner, not its successor if the local UI discards it before completion.
    private Guidance? ProtectedHead => preparingHead ?? (PendingGuidanceError == null ? null : guidance.FirstOrDefault());

    public Task<bool> RemoveQueuedAsync(string id) => InvokeAsync(() => RemoveQueued(id, manualOnly: false));

    internal Task<bool> RemoveManualQueuedAsync(string id, CancellationToken token) =>
        InvokeAsync(() => RemoveQueued(id, manualOnly: true), token);

    private bool RemoveQueued(string id, bool manualOnly)
    {
        int index = guidance.FindIndex(item => item.Id == id && (manualOnly ? item.CanRecall(ProtectedHead) : item.Visible));
        if (index < 0) return false;
        if (guidance[index] is { ChildId: { } child, ResultId: { } receipt })
            store.DismissAgentResult(ConversationId, child, receipt);
        var voice = guidance[index].Voice;
        guidance.RemoveAt(index);
        ReleaseAgentWhenIdle();
        if (index == 0) { skipGuidancePreparation = false; PendingGuidanceError = null; }
        NotifyQueue();
        voice?.Claim.TrySetResult(null);
        if (voice?.FramePath is { } path) store.ReleaseVoiceFrame(path);
        return true;
    }

    public Exception? PendingGuidanceError { get; private set; }
    public Task RetryGuidanceAsync() => InvokeAsync(() => { blockAutomaticGuidance = false; PendingGuidanceError = null; DrainGuidance(); return true; });
    private Guidance? preparingHead;
    private bool preparingGuidance => preparingHead != null;
    private bool skipGuidancePreparation;
    private readonly List<Guidance> guidance = [];
    public Task<int> PendingGuidanceCountAsync() => InvokeAsync(() => guidance.Count);

    public Task<SendReceipt> SendOrQueueAsync(JsonObjectPayload input, Func<JsonObjectPayload, DirectSendRequest> buildRequest,
        Func<ExecutionContext, Task<ExecutionOutcome>> worker, CancellationToken token = default) =>
        SendOrQueuePreparedAsync(input, buildRequest, worker, null, token);

    internal Task<SendReceipt> SendOrQueuePreparedAsync(JsonObjectPayload input, Func<JsonObjectPayload, DirectSendRequest> buildRequest,
        Func<ExecutionContext, Task<ExecutionOutcome>> worker, Func<Task<PreparedGuidance?>>? prepare,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(buildRequest);
        ArgumentNullException.ThrowIfNull(worker);
        return SendOrQueueBatchAsync(input, (value, _) => new(buildRequest(value), worker), prepare, token);
    }

    internal Task<SendReceipt> SendOrQueueBatchAsync(JsonObjectPayload input,
        Func<JsonObjectPayload, DraftConsumption?, PreparedGuidance> build, Func<Task<PreparedGuidance?>>? prepare,
        CancellationToken token, bool requiresExistingHistory = false, VoiceAdmission? voice = null,
        RemoteInputIdentity? remote = null, DraftConsumption? draft = null, CancellationToken admissionClosed = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(build);
        UserInputPayload.Validate(input);
        if (remote != null)
        {
            // The receipt is trusted transport metadata, never an input field supplied by the composer.
            ArgumentException.ThrowIfNullOrWhiteSpace(remote.ClientId);
            var value = System.Text.Json.Nodes.JsonNode.Parse(input.Json)!.AsObject();
            value["filoClientId"] = remote.ClientId;
            input = new JsonObjectPayload(value.ToJsonString());
        }
        return InvokeAsync(() =>
        {
            if (remote != null)
            {
                var graph = store.ReadSnapshot(ConversationId);
                bool Duplicate(StoredMessage m) => m.Role == StoredMessageRole.User && Guidance.ClientOf(m.Payload) == remote.ClientId;
                if (remote.Existing != (graph != null) || graph?.Messages.Any(Duplicate) == true ||
                    guidance.Any(g => g.RemoteClientId == remote.ClientId) || ownedRun?.Messages.Any(Duplicate) == true ||
                    !remote.Existing && (state is not RunState.Idle || guidance.Count != 0))
                    throw new InvalidOperationException();
            }
            // A fresh chat has no context to compact. Admit its first turn directly
            // so the caller can await durable acceptance before switching owners.
            bool direct = state is RunState.Idle && guidance.Count == 0 &&
                (prepare is null || requiresExistingHistory && store.ReadChatHeader(ConversationId) is null);
            admissionClosed.ThrowIfCancellationRequested();
            if (remote != null) token.ThrowIfCancellationRequested();
            if (direct)
            {
                var (request, worker) = build(input, draft);
                ValidateGuidanceRequest(request);
                // A remote installation owns admission through the mailbox wait.
                // Once admitted, the desktop owns the turn across disconnects.
                admissionClosed.ThrowIfCancellationRequested();
                if (remote != null) token.ThrowIfCancellationRequested();
                blockAutomaticGuidance = false;
                return new SendReceipt(StartSend(request, worker, remote == null ? token : CancellationToken.None), false);
            }
            blockAutomaticGuidance = false;
            bool preparing = state is RunState.Idle && guidance.Count == 0 && prepare is not null;
            if (!preparing)
            {
                var identity = new RunEffectIdentity(ConversationId, NextOwnerToken(), Guid.NewGuid().ToString("N"), 0,
                    "guidance-" + Guid.NewGuid().ToString("N"));
                var decision = Apply(new ConversationCommand.SendRequested(identity, hasPendingGuidance: guidance.Count != 0));
                if (decision.Rejection is not null || !decision.Effects.Any(e => e is RunEffect.AcceptGuidance or
                    RunEffect.AwaitRunRelease or RunEffect.DrainGuidanceFirst)) return new SendReceipt(null, false);
            }
            // Queue acceptance transfers the draft once. Building the eventual
            // merged request must never consume whatever the editor now owns.
            var queued = new Guidance(input, batch => build(batch, null), prepare)
                { ManualInput = !input.Element.TryGetProperty("source", out _), Preparing = preparing, Voice = voice };
            guidance.Add(queued);
            try
            {
                if (preparing) SyncQueuedMedia(draft);
                else NotifyQueue(draft);
            }
            catch
            {
                guidance.Remove(queued);
                throw;
            }
            if (state is RunState.Idle) DrainGuidance();
            return new SendReceipt(null, true) { QueueId = queued.Id, QueuedVoiceRun = voice?.Claim.Task };
        }, token);
    }

    private void ValidateGuidanceRequest(DirectSendRequest request)
    {
        if (request.ConversationId != ConversationId) throw new ArgumentException("Guidance belongs to another conversation.");
    }

    private bool blockAutomaticGuidance;
    private PreparedGuidance? afterRun;
    private Guidance? afterCompact;
    private sealed class ToolBoundaryHandoff : Exception { }

    internal Task BlockAutomaticGuidanceAsync(ExecutionContext context) => InvokeOwnedAsync(() =>
    { if (ownedRun?.Context == context) blockAutomaticGuidance = true; return true; });

    internal async Task HandoffToolBoundaryAsync(ExecutionContext context, PreparedGuidance? compact,
        Func<JsonObjectPayload, DirectSendRequest> build, Func<ExecutionContext, Task<ExecutionOutcome>> worker)
    {
        bool accepted = await InvokeOwnedAsync(() =>
        {
            if (ownedRun?.Context != context || state is not RunState.Active active || active.ProviderPhase is not null ||
                active.ToolPhase is not RunToolPhase.None) return false;
            if (compact is null && guidance.All(item => item.ChildId != null)) return false;
            if (compact is not null) afterRun = compact;
            else blockAutomaticGuidance = false;
            afterCompact = new Guidance(new JsonObjectPayload("{\"text\":\"Continue.\"}"), value => new(build(value), worker), SkipPreparation: true);
            ownedRun.Handoff = true;
            return true;
        }).ConfigureAwait(false);
        if (accepted) throw new ToolBoundaryHandoff();
    }

    private void ContinueAfterRun(AcceptedRun work, ExecutionResult result)
    {
        bool compact = work.CurrentModelId.StartsWith("compact_", StringComparison.Ordinal);
        if (Volatile.Read(ref closing) != 0) { afterRun = null; afterCompact = null; return; }
        if (work.Handoff && (!result.Persisted || result.Status != RunStatus.Completed))
        { afterRun = null; afterCompact = null; }
        if (work.Handoff && result.Persisted && result.Error is null && result.Status == RunStatus.Completed && afterRun is { } prepared)
        {
            afterRun = null;
            var run = StartSend(prepared.Request, prepared.Worker, CancellationToken.None, claimedBatch: true);
            if (run is null) { blockAutomaticGuidance = true; return; }
            ownedRun!.AutomaticCompact = true;
            return;
        }
        if (work.AutomaticCompact)
        {
            var row = store.ReadSnapshot(ConversationId)?.Messages.SingleOrDefault(value => value.Id == work.CurrentModelId);
            if (!result.Persisted || result.Error is not null || result.Status != RunStatus.Completed || row?.Status != StoredMessageStatus.Success)
            { blockAutomaticGuidance = true; afterCompact = null; return; }
            skipGuidancePreparation = true;
        }
        if ((work.Handoff && result.Status == RunStatus.Completed) || work.AutomaticCompact)
        {
            var continuation = afterCompact;
            afterCompact = null;
            if (guidance.Count == 0 && continuation is not null) guidance.Add(continuation);
        }
        if (result.Persisted && (!compact || result.Status == RunStatus.Completed)) DrainGuidance();
    }

    internal bool CanAdmitAutomation => !blockAutomaticGuidance && afterCompact is null && state is RunState.Idle && ownedRun is null && guidance.Count == 0 && !preparingGuidance && Volatile.Read(ref closing) == 0;
    internal ExecutionRun? StartAutomation(DirectSendRequest request, Func<ExecutionContext, Task<ExecutionOutcome>> worker, CancellationToken token) =>
        CanAdmitAutomation ? StartSend(request, worker, token) : null;

    internal string? QueueAgentInput(JsonObjectPayload input, Func<JsonObjectPayload, PreparedGuidance> build,
        Func<Task<PreparedGuidance?>>? prepare, string? child = null, string? result = null)
    {
        if (child != null)
        {
            if (guidance.Concat(ownedRun?.ClaimedGuidance ?? []).Any(g => g.ChildId == child && g.ResultId == result)) return null;
            guidance.RemoveAll(g => g.ChildId == child);
        }
        var entry = new Guidance(input, build, prepare) { ChildId = child, ResultId = result };
        guidance.Add(entry);
        NotifyQueue();
        return entry.Id;
    }

    internal void DrainAgentInput() => DrainGuidance();

    private void RetireAgentGuidance()
    {
        if (guidance.RemoveAll(g => g.ChildId != null && !store.HasPendingAgentResult(ConversationId, g.ChildId, g.ResultId!)) != 0)
            NotifyQueue();
    }

    private void DrainGuidance()
    {
        if (graphMaintenance || blockAutomaticGuidance || Volatile.Read(ref closing) != 0 || state is not RunState.Idle || ownedRun is not null || guidance.Count == 0 || preparingGuidance) return;
        RetireAgentGuidance();
        if (guidance.Count == 0) return;
        if (!skipGuidancePreparation && !guidance[0].SkipPreparation && guidance[0].Prepare is { } prepare)
        {
            var head = guidance[0];
            preparingHead = head;
            Track(Task.Run(async () =>
            {
                PreparedGuidance? prepared = null;
                Exception? failure = null;
                try { prepared = await prepare().ConfigureAwait(false); }
                catch (Exception error) { failure = error; }
                await InvokeOwnedAsync(() =>
                {
                    preparingHead = null;
                    if (guidance.Count == 0 || !ReferenceEquals(head, guidance[0]))
                    {
                        DrainGuidance();
                        return false;
                    }
                    head.Preparing = false;
                    if (failure is not null) { PendingGuidanceError = failure; NotifyQueue(); return false; }
                    if (graphMaintenance || Volatile.Read(ref closing) != 0) { NotifyQueue(); return false; }
                    PendingGuidanceError = null;
                    if (prepared is not null)
                    {
                        var compact = StartSend(prepared.Request, prepared.Worker, CancellationToken.None, claimedBatch: true);
                        if (compact is null) { NotifyQueue(); return false; }
                        skipGuidancePreparation = true;
                        NotifyQueue();
                    }
                    else
                    {
                        skipGuidancePreparation = true;
                        DrainGuidance();
                        if (guidance.Contains(head)) NotifyQueue();
                    }
                    return true;
                }).ConfigureAwait(false);
                return true;
            }));
            return;
        }
        skipGuidancePreparation = false;
        // The mailbox owns this exact batch until durable acceptance; newer input cannot overtake it.
        var batch = guidance.ToArray();
        try
        {
            var merged = UserInputPayload.Merge(batch.Select(item => item.Input));
            var (request, worker) = batch[0].Build(merged);
            ValidateGuidanceRequest(request);
            var run = StartSend(request, worker, CancellationToken.None, claimedBatch: true, batch: batch);
            if (run is null) return;
            guidance.RemoveRange(0, batch.Length);
            ownedRun!.ClaimedGuidance = batch;
            foreach (var item in batch) item.Voice?.Claim.TrySetResult(run);
            PendingGuidanceError = null;
            NotifyQueue();
        }
        catch (Exception error)
        {
            PendingGuidanceError = error;
            NotifyQueue();
            // No accepted Run means the original batch remains at the front for an explicit retry.
        }
    }
}
