using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agora.Runtime.Sync;
using Xunit;

namespace Agora.Runtime.Tests.Sync;

public sealed class HistoryReplicaTests
{
    private static string Id(int n) => n.ToString("x64");
    private static readonly string Root = Id(900);

    private static HistoryNode ReadNode(JsonElement row) => new(
        Id(row[0].GetInt32()),
        row[1].ValueKind == JsonValueKind.Null ? null : Id(row[1].GetInt32()),
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(row[2].GetString()!))));

    [Fact]
    public void SharedGraphVectors()
    {
        using var stream = typeof(HistoryReplicaTests).Assembly.GetManifestResourceStream("sync-graph-v1.json");
        using var document = JsonDocument.Parse(stream!);
        Assert.Equal(12, document.RootElement.GetArrayLength());
        foreach (var item in document.RootElement.EnumerateArray())
        {
            TestContext.Current.TestOutputHelper?.WriteLine(item.GetProperty("name").GetString()!);
            string[] Ids(string key) => item.GetProperty(key).EnumerateArray().Select(v => Id(v.GetInt32())).ToArray();
            var nodes = item.GetProperty("nodes").EnumerateArray().Select(ReadNode).ToArray();
            void Check(HistoryReplica replica)
            {
                var result = replica.Project();
                Assert.Equal(Ids("visible"), result.Visible.Select(n => n.Id));
                Assert.Equal(Ids("hidden"), result.Hidden.Select(n => n.Id));
                Assert.Equal(Ids("pending"), result.Pending);
                Assert.Equal(Ids("quarantined"), result.Quarantined);
                foreach (var node in result.Visible.Concat(result.Hidden))
                    Assert.Contains(node, nodes);
            }

            var parts = nodes.Select(n => new HistoryReplica(Root, [n]))
                .Append(new HistoryReplica(Root, removedBranches: Ids("removed")))
                .Append(new HistoryReplica(Root, closed: item.GetProperty("closed").GetBoolean())).ToArray();
            for (var seed = 0; seed < 24; seed++)
            {
                new Random(seed).Shuffle(parts);
                var left = parts.Take(parts.Length / 2).Aggregate(new HistoryReplica(Root), (a, b) => a.Merge(b));
                var right = parts.Skip(parts.Length / 2).Aggregate(new HistoryReplica(Root), (a, b) => a.Merge(b));
                var joined = left.Merge(right);
                Check(joined);
                Check(right.Merge(left).Merge(joined));
                Check(parts.Reverse().Aggregate(new HistoryReplica(Root), (a, b) => b.Merge(a)));
            }
        }
    }

    [Fact]
    public void MissingParentResolvesWithoutMutatingSource()
    {
        var child = new HistoryNode(Id(2), Id(1), Id(4));
        var parent = new HistoryNode(Id(1), null, Id(3));
        var waiting = new HistoryReplica(Root, [child]);
        var complete = waiting.Merge(new HistoryReplica(Root, [parent]));
        Assert.Equal(new[] { parent, child }, complete.Project().Visible);
        Assert.Equal(new[] { child.Id }, waiting.Project().Pending);
    }

    [Fact]
    public void RejectInvalidIdsAndOtherIncarnations()
    {
        Assert.Throws<ArgumentException>(() => new HistoryReplica(Root).Merge(new HistoryReplica(Id(0))));
        Assert.Throws<ArgumentException>(() => new HistoryNode(new string('A', 64), null, Root));
        Assert.Throws<ArgumentException>(() => new HistoryNode(Root, "", Root));
        Assert.Throws<ArgumentException>(() => new HistoryNode(Root, null, "x"));
        Assert.Throws<ArgumentException>(() => new HistoryReplica(Root, removedBranches: [""]));
    }

    [Fact]
    public void DeepHistoryIsIterative()
    {
        var chain = Enumerable.Range(1, 20_000)
            .Select(i => new HistoryNode(Id(i), i == 1 ? null : Id(i - 1), Id(0))).ToArray();
        var view = new HistoryReplica(Root, chain.Reverse(), [Id(10_001)]).Project();
        Assert.Equal(chain.Take(10_000), view.Visible);
        Assert.Equal(chain.Skip(10_000), view.Hidden);
    }
}
