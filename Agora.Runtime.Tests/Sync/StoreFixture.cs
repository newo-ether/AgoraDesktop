using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Agora.Runtime;
using Agora.Runtime.Sync;
using Agora.Storage;

public sealed class StoreFixture : IDisposable
{
    public string PathName { get; }
    public SqliteConversationStore Store { get; }
    public StoreFixture(string tempDirectory, string label = "desktop", bool reopen = false)
    {
        Directory.CreateDirectory(tempDirectory);
        PathName = Path.GetFullPath(Path.Combine(tempDirectory, reopen ? "reopen.sqlite" : label + "-" + Guid.NewGuid().ToString("N") + ".sqlite"));
        Store = new SqliteConversationStore(PathName);
    }

    public string Seed(string pair, string input = "Hello 🙂", string reply = "First answer")
    {
        var id = Guid.NewGuid().ToString("N");
        Send(id, input, reply, null);
        return Store.ShareSync(pair, id);
    }

    public SyncChat Snapshot(string pair) => Store.ExportSync(pair).Single();

    public DurableGraphSnapshot Local(string pair) =>
        Store.ReadSnapshot(Store.SharedSync(pair).Single().Key)!;

    // By default, fork from the first assistant message, even after another branch has arrived.
    public void Branch(string pair, string input = "same input", string reply = "desktop branch",
        string? parentText = null, string? conversationId = null)
    {
        var local = conversationId == null ? Local(pair) : Store.ReadSnapshot(conversationId)!;
        var parent = local.Messages.Single(m => m.Role == StoredMessageRole.Model &&
            (parentText == null
                ? local.Messages.Any(p => m.ParentId == p.Id && p.ParentId == null)
                : m.Payload.Element.GetProperty("text").GetString() == parentText));
        Send(local.Conversation.Id, input, reply, parent);
    }

    public void Check(string pair, int runs, int messages, string? selectedText = null)
    {
        var graph = Local(pair);
        if (graph.Runs.Count != runs || graph.Messages.Count != messages || graph.Runs.Any(r => r.IsLive))
            throw new InvalidOperationException("Unexpected durable history");
        if (selectedText == null) return;
        string? cursor = null;
        for (int i = 0; i < graph.Messages.Count; i++)
        {
            var edge = graph.MessageSelections.SingleOrDefault(e => e.ParentId == cursor);
            if (edge == null) break;
            cursor = edge.ChildId;
        }
        if (graph.Messages.Single(m => m.Id == cursor).Payload.Element.GetProperty("text").GetString() != selectedText)
            throw new InvalidOperationException("Selected branch drifted");
    }

    private void Send(string conversation, string text, string reply, StoredMessage? parent)
    {
        string run = Guid.NewGuid().ToString("N"), user = Guid.NewGuid().ToString("N"), answer = Guid.NewGuid().ToString("N");
        var identity = new RunEffectIdentity(conversation, 1, run, 0, "input");
        var body = JsonSerializer.Serialize(new { text, images = Array.Empty<string>(), attachmentMeta = "{\"items\":[]}" });
        var previous = Store.ReadSnapshot(conversation);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var created = previous is null ? new StoredConversation(conversation, "Sync fixture", "test-model", now, now) : null;
        Store.AdmitGraph(identity, new StoredRun(run, conversation, parent?.RunId, RunStatus.Active, 0, now, now),
            [new(user, conversation, parent?.Id, run, 0, StoredMessageRole.User, StoredMessageStatus.Success, now,
                 consumedAtPass: 0, payload: new JsonObjectPayload(body)),
             new(answer, conversation, user, run, 1, StoredMessageRole.Model, StoredMessageStatus.Sending, now,
                 "GPT 6.3 Astra", payload: new JsonObjectPayload("{\"text\":\"\"}"))],
            [new(parent?.Id, user), new(user, answer)], "test-model", now, true, created, previous?.MessageSelections);
        var patch = new JsonObjectPayload(JsonSerializer.Serialize(new { text = reply }));
        if (!Store.FinishRun(identity, RunStatus.Completed, RunEndReason.ModelCompleted,
            [new StoredCheckpoint(answer, StoredMessageStatus.Success, patch)], now + 1, false))
            throw new InvalidOperationException("Unable to settle fixture");
    }

    public void Dispose() => Store.Dispose();
}
