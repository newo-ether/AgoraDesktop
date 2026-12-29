using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class CompactHistoryTests
{
    private static StoredMessage Row(string id, string? parent, string run, int sequence,
        StoredMessageRole role = StoredMessageRole.Model, StoredMessageStatus status = StoredMessageStatus.Success) =>
        new(id, "chat", parent, run, sequence, role, status, 1,
            payload: new JsonObjectPayload(JsonSerializer.Serialize(new
            {
                text = id, segments = new[] { new { type = "tool", toolName = "read", toolArgs = id, toolResult = id } }
            })));

    [Fact]
    public void LegacyResultsKeepInputOrderForTiesAndDoNotRescanHistoryForEveryCall()
    {
        var rows = new List<StoredMessage>();
        var selected = new List<StoredMessage>();
        var expected = new List<StoredMessage>();
        for (int i = 0; i < 512; i++)
        {
            var model = Row($"m{i}", null, $"run{i}", 0);
            var b = Row($"b{i}", model.Id, model.RunId, 2, StoredMessageRole.User);
            var a = Row($"a{i}", model.Id, model.RunId, 2, StoredMessageRole.User);
            var first = Row($"f{i}", model.Id, model.RunId, 1, StoredMessageRole.User);
            rows.AddRange([model, b, a, first,
                Row($"s{i}", model.Id, "unrelated", 1, StoredMessageRole.User),
                Row($"e{i}", model.Id, model.RunId, 1, StoredMessageRole.User, StoredMessageStatus.Error)]);
            selected.Add(model);
            expected.AddRange([model, first, b, a]);
        }
        var history = new ObservedRows(rows);
        Assert.Equal(expected, CompactHistory.ExpandToolResults(history, selected));
        Assert.InRange(history.Scans, 1, 2);
    }

    private sealed class ObservedRows(List<StoredMessage> rows) : IReadOnlyCollection<StoredMessage>
    {
        public int Count => rows.Count;
        public int Scans { get; private set; }

        public IEnumerator<StoredMessage> GetEnumerator()
        {
            Scans++;
            return rows.GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void PhysicalToolChainsKeepDepthFirstOrderAndOneCopyOfEveryResult()
    {
        var model = Row("model", null, "run", 0);
        var chain = new List<StoredMessage>();
        var last = model;
        for (int index = 0; index < 4096; index++)
        {
            var call = Row($"tool_{index}", last.Id, "run", index * 2 + 1);
            last = Row($"result_{index}", call.Id, "run", index * 2 + 2, StoredMessageRole.User);
            chain.AddRange([call, last]);
        }
        var sibling = Row("tool_z", model.Id, "run", 1);
        var rows = new List<StoredMessage> { model, sibling, Row("tool_a", model.Id, "foreign", 1) };
        rows.AddRange(chain);
        // Same sequence and timestamp sort by ID. The dangling segment on the
        // model itself follows every durable tool row, including the sibling.
        Assert.Equal(chain.Append(sibling).Append(model), CompactHistory.ExpandToolResults(rows, [model, last]));
    }

    [Fact]
    public void AKeptResultRetainsItsRequestAndOnlyAutomaticCompactionRequiresAnOlderPrefix()
    {
        var call = Row("model", null, "r", 0);
        var result = Row("reply", "model", "r", 1, StoredMessageRole.User);
        var graph = new DurableGraphSnapshot(new("chat", "fixture", null, 1, 1), [], [call, result], [], []);
        Assert.Null(CompactHistory.RetainedText(graph, [call], 1, automatic: true));
        Assert.Equal("[Assistant]\nmodel\n\n[User]\nreply", CompactHistory.RetainedText(graph, [call], 1, automatic: false));
        Assert.Equal("", CompactHistory.RetainedText(graph, [call], 0, automatic: true));
    }
}
