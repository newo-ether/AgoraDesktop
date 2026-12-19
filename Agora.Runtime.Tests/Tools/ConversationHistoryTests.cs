using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConversationHistoryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly OpenAiChatConfiguration Config = new(new Uri("https://example.invalid/chat/completions"), "model");
    private static AgentToolRegistry Registry(DesktopRuntime runtime, string caller = "main") =>
        runtime.BuildTools(caller, Config, false);

    private static async Task<JsonNode> Run(AgentToolRegistry tools, string name, object args)
    {
        var result = await tools.ExecuteAsync(new ProviderToolCall("c", "c", "conversation_" + name,
            JsonSerializer.Serialize(args), JsonSerializer.SerializeToElement(new { })), Token);
        return JsonNode.Parse(result.Content)!;
    }

    private static DesktopRuntime Fixture(bool access = true, int count = 12)
    {
        var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Settings.Update(settings => settings["accessPastConversations"] = access);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = runtime.Paths.Database, ForeignKeys = true, Pooling = false }.ToString());
        db.Open();
        using var tx = db.BeginTransaction();
        void Insert(string sql, params object?[] values)
        {
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = sql;
            for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$" + i, values[i] ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
        foreach (string id in new[] { "main", "other", "child", "foreign" })
        {
            string? owner = id switch { "child" => "main", "foreign" => "other", _ => null };
            string payload = owner is null ? "{}" : JsonSerializer.Serialize(new { origin = "subagent", parentConversationId = owner });
            Insert("INSERT INTO conversations VALUES ($0,$0,NULL,$1,0,0,$2)", id, id == "main" ? 2 : 1, payload);
            Insert("INSERT INTO runs VALUES ($0,$0,NULL,2,0,0,0,NULL,1,0,NULL,'{}')", id);
            string? previous = null;
            for (int i = 0; i < (id == "main" ? count : 1); i++)
            {
                string text = id != "main" ? "sample " + id : i is 2 or 4 ? "sample history" : i == 7 ? "中文 10%_off" :
                    i >= 12 ? "sample bulk" : $"item {i}";
                string row = id + i;
                Insert("INSERT INTO messages VALUES($0,$1,$2,$1,$3,NULL,$4,4,$5,NULL,$6)", row, id, previous, i, i % 2, i * 1000,
                    JsonSerializer.Serialize(new { text, thinking = "not-readable", attachment = "sensitive" }));
                previous = row;
            }
        }
        Insert("INSERT INTO messages VALUES('hidden','main','main0','main',900,NULL,1,4,0,NULL,'{\"text\":\"sample hidden\"}')");
        Insert("INSERT INTO message_selections VALUES('main','main0','main1')");
        Insert("INSERT INTO messages VALUES('tool_1','other','other0','other',1,NULL,1,4,0,NULL,'{\"text\":\"sample tool\"}')");
        Insert("INSERT INTO messages VALUES('toolResult','other','tool_1','other',2,NULL,0,4,0,NULL,'{\"text\":\"sample tool result\",\"segments\":[{\"toolResult\":{}}]}')");
        Insert("UPDATE messages SET payload=$0 WHERE id='main3'", JsonSerializer.Serialize(new
        {
            text = "item 3",
            segments = new[]
            {
                new
                {
                    type = "citation",
                    content = CitationPolicy.Encode(CitationPolicy.Create("test", "url",
                        "Published handbook", "https://example.invalid/ref")!)
                }
            }
        }));
        tx.Commit();
        return runtime;
    }

    [Fact]
    public async Task ExplicitDenialAndRevokingEitherGateStopsAnExistingRegistry()
    {
        await using var runtime = Fixture(false);
        Assert.False(runtime.AccessPastConversations);
        Assert.DoesNotContain(Registry(runtime).Entries, tool => tool.Name.StartsWith("conversation_", StringComparison.Ordinal));
        Assert.Equal(3, runtime.SearchDrawerMessages("sample", Token).Count);
        runtime.Settings.Update(root => root["accessPastConversations"] = true);
        var registry = Registry(runtime);
        Assert.Contains(registry.Entries, tool => tool.Name == "conversation_search");
        Assert.DoesNotContain(Registry(runtime, "child").Entries, tool => tool.Name == "conversation_read");
        await runtime.SetChatToolGroupAsync("main", "past_conversations", false);
        Assert.Equal("access_denied", (await Run(registry, "list", new { }))["error"]!.ToString());
        Assert.DoesNotContain(Registry(runtime).Entries, tool => tool.Name == "conversation_list");
        Assert.Contains(Registry(runtime, "other").Entries, tool => tool.Name == "conversation_list");
        await runtime.SetChatToolGroupAsync("main", "past_conversations", true);
        runtime.Settings.Update(root => root["accessPastConversations"] = false);
        Assert.Equal("access_denied", (await Run(registry, "read", new { conversation_id = "current" }))["error"]!.ToString());
    }

    [Fact]
    public async Task ListAndReadUseSelectedBranchWithOwnershipAndCursorChecks()
    {
        await using var runtime = Fixture();
        var tools = Registry(runtime);
        var list = await Run(tools, "list", new { limit = 1 });
        Assert.Equal(2, list["total"]!.GetValue<int>());
        Assert.True(list["has_more"]!.GetValue<bool>());
        Assert.Equal("main", list["conversations"]![0]!["id"]!.ToString());
        var first = await Run(tools, "read", new { conversation_id = "current", limit = 2 });
        Assert.Equal(12, first["total_messages"]!.GetValue<int>());
        Assert.Equal("main1", first["next_after_message_id"]!.ToString());
        Assert.DoesNotContain("sensitive", first.ToJsonString());
        Assert.DoesNotContain("not-readable", first.ToJsonString());
        var second = await Run(tools, "read", new { conversation_id = "main", offset = 8, after_message_id = "main1" });
        Assert.Equal("main2", second["messages"]![0]!["message_id"]!.ToString());
        Assert.False(second["has_more"]!.GetValue<bool>());
        var stale = await Run(tools, "read", new { conversation_id = "main", after_message_id = "hidden" });
        Assert.Equal("cursor_not_found", stale["error"]!.ToString());
        var child = await Run(tools, "read", new { conversation_id = "child" });
        Assert.Equal(1, child["total_messages"]!.GetValue<int>());
        Assert.Equal("not_found", (await Run(tools, "read", new { conversation_id = "foreign" }))["error"]!.ToString());
        Assert.Equal(1, (await Run(tools, "read", new { conversation_id = "other" }))["total_messages"]!.GetValue<int>());
    }

    [Fact]
    public async Task SearchMatchesLiteralTextAndMergesSelectedWindowsWithoutPrivateContent()
    {
        await using var runtime = Fixture();
        var tools = Registry(runtime);
        var result = await Run(tools, "search", new { query = "SAMPLE", conversation_id = "current", context_window = 4 });
        Assert.Equal(1, result["count"]!.GetValue<int>());
        var window = result["results"]![0]!;
        Assert.Equal(2, window["match_count"]!.GetValue<int>());
        Assert.Equal(7, window["messages"]!.AsArray().Count);
        Assert.DoesNotContain("hidden", result.ToJsonString());
        Assert.DoesNotContain("sensitive", result.ToJsonString());
        Assert.Equal("main7", Assert.Single(runtime.SearchDrawerMessages("10%_", Token)).MessageId);
        Assert.Equal("main7", Assert.Single(runtime.SearchDrawerMessages("中文", Token)).MessageId);
        Assert.Empty(runtime.SearchDrawerMessages("not-readable", Token));
        Assert.Equal("main3", Assert.Single(runtime.SearchDrawerMessages("handbook", Token)).MessageId);
        var prior = await Run(tools, "search", new { query = "sample", exclude_current = true });
        Assert.Equal("other", prior["results"]![0]!["conversation_id"]!.ToString());
        Assert.Equal(1, prior["count"]!.GetValue<int>());
        var range = await Run(tools, "search", new { query = "sample", after = "1970-01-01T00:00:02Z", before = "1970-01-01T00:00:04Z", participant = "user" });
        Assert.Equal(1, range["results"]![0]!["match_count"]!.GetValue<int>());
        Assert.Equal("invalid_participant", (await Run(tools, "search", new { query = "sample", participant = "bad" }))["error"]!.ToString());
        Assert.Equal("invalid_time", (await Run(tools, "search", new { query = "sample", before = "bad" }))["error"]!.ToString());
        Assert.Equal("invalid_exclude_current", (await Run(tools, "search", new { query = "sample", exclude_current = 1 }))["error"]!.ToString());
    }

    [Fact]
    public async Task LargeHistoryRemainsBoundedBySearchAndReadSettings()
    {
        await using var runtime = Fixture(count: 260);
        runtime.Settings.Update(root => { root["searchMatchLimit"] = 5; root["searchContextWindow"] = 4; });
        var tools = Registry(runtime);
        var found = await Run(tools, "search", new { query = "bulk" });
        Assert.Equal(5, found["results"]![0]!["match_count"]!.GetValue<int>());
        Assert.Equal(20, runtime.SearchDrawerMessages("bulk", Token).Count);
        var page = await Run(tools, "read", new { conversation_id = "current", limit = 1000 });
        Assert.Equal(100, page["messages"]!.AsArray().Count);
        var first = runtime.Store.ReadSelectedHistory("main", null, Token, ids => ids.Take(5))!;
        Assert.Equal(260, first.Total);
        Assert.Equal(5, first.Messages.Count);
        Assert.Throws<InvalidDataException>(() => runtime.Store.ReadSelectedHistory("main", null, Token, _ => ["hidden"]));
    }
}
