using System.Text.Json;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

internal sealed record RemoteInputIdentity(string ClientId, bool Existing);

// A page may straddle a mailbox handoff. Share only the proposed run ID,
// never the worker, input payload, or a mutable queue outside the mailbox.
internal sealed class QueueClaim
{
    internal volatile string? RunId;
}

public sealed record QueuedMessage(string Id, string Text, int AttachmentCount)
{
    internal string? ClientId { get; init; }
    internal bool Removable { get; init; }
    internal QueueClaim? Claim { get; init; }

    internal static IEnumerable<QueuedMessage> AtSnapshot(QueuedMessage[] captured, DurableGraphSnapshot graph)
    {
        HashSet<string>? durable = null;
        foreach (var item in captured)
        {
            var runId = item.Claim?.RunId;
            if (runId == null) yield return item;
            else if (!(durable ??= graph.Runs.Select(r => r.Id).ToHashSet(StringComparer.Ordinal)).Contains(runId))
                yield return item with { Removable = false };
        }
    }
}

public sealed record SendReceipt(ExecutionRun? Run, bool Queued)
{
    public string? QueueId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Task<ExecutionRun?>? QueuedVoiceRun { get; internal init; }
}

internal delegate PreparedGuidance BuildGuidance(JsonObjectPayload input, DraftConsumption? draft, IReadOnlySet<string>? deniedGroups);

internal sealed record Guidance(JsonObjectPayload Input, BuildGuidance Build,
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
    public QueueClaim Claim { get; } = new();

    public static QueuedMessage[] CaptureManual(IEnumerable<Guidance> waiting, Guidance? protectedItem, Guidance[]? admitting) =>
        (admitting ?? []).Concat(waiting).Where(item => item.VisibleToRemote)
            .Select(item => item.Preview(item.CanRecall(protectedItem)) with { Claim = item.Claim }).ToArray();

    internal IReadOnlySet<string>? DeniedGroups { get; init; }

    internal static PreparedGuidance PrepareBatch(Guidance[] batch)
    {
        var selected = batch[^1];
        var denied = batch.SelectMany(item => item.DeniedGroups ?? Enumerable.Empty<string>())
            .ToHashSet(StringComparer.Ordinal);
        return selected.Build(selected.Input, null, denied);
    }

    // One admission path for direct input, every retained FIFO entry and no-input continuations.
    // Publish the proposed Run to Remote before dispatching the transaction.
    internal static StoredMessage[] AdmissionRows(DirectSendRequest request, Guidance[]? batch,
        string runId, long at, string modelId)
    {
        int count = request.PersistInput ? batch?.Length ?? 1 : 0;
        var rows = new StoredMessage[count + 1];
        var parent = request.ParentMessageId;
        for (var i = 0; i < count; i++)
        {
            var item = batch?[i];
            if (item != null) item.Claim.RunId = runId;
            var id = item?.Id ?? Guid.NewGuid().ToString("N");
            rows[i] = new StoredMessage(id, request.ConversationId, parent, runId, i, StoredMessageRole.User,
                StoredMessageStatus.Success, at, consumedAtPass: 0, payload: item?.Input ?? request.Input);
            parent = id;
        }
        rows[count] = new StoredMessage(modelId, request.ConversationId, parent, runId, count, StoredMessageRole.Model,
            StoredMessageStatus.Sending, at, request.ModelName, payload: new JsonObjectPayload("{\"text\":\"\"}"));
        return rows;
    }

    internal static OpenAiChatConfiguration ResolveSelection(OpenAiChatConfiguration selected,
        Func<string, ChatModelState> resolve)
    {
        if (selected.Model == selected.ApiModel) return selected;
        var current = resolve(selected.Model).Configuration;
        if (current == null || current.Model != selected.Model || current.ApiModel != selected.ApiModel ||
            current.Endpoint != selected.Endpoint || current.Protocol != selected.Protocol ||
            selected.AccountTransport?.Current?.Invoke() == false)
            throw new InvalidOperationException("The queued model is no longer available.");
        return current;
    }

    public static void Restore(List<Guidance> waiting, Guidance[] failed)
    {
        foreach (var item in failed) item.Claim.RunId = null;
        waiting.InsertRange(0, failed);
    }

    public bool Visible => !Preparing && !SkipPreparation;
    public bool VisibleToRemote => Visible && ManualInput;
    public bool CanRecall(Guidance? protectedItem) => VisibleToRemote && Voice == null && !ReferenceEquals(this, protectedItem);
    public VoiceAdmission? Voice { get; init; }
    public string? RemoteClientId => ClientOf(Input);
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
