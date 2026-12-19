using System.Text.Json;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests.ToolPresentation;

public class ToolLabelsTests
{
    private static JsonElement Segment(string toolName, object? toolArgs = null, object? toolResult = null,
        string? toolState = null) => JsonSerializer.SerializeToElement(new { toolName, toolArgs, toolResult, toolState });

    [Theory]
    [InlineData("read_memory_file", "MEMORY_READ", "Read Memory")]
    [InlineData("read_active_memory", "MEMORY_READ", "Read Active Memory")]
    [InlineData("file_read", "FILE_READ", "Read File")]
    [InlineData("read_skill_file", "SKILL_READ", "Read skill")]
    [InlineData("gemini_google_search", "WEB_SEARCH", "Google Search")]
    [InlineData("phone_claim", "PHONE", "Claim Control")]
    [InlineData("mcp_server_read-current.user_aabbcc", "MCP", "Read Current User")]
    [InlineData("custom_task", "UNKNOWN", "Custom Task")]
    public void ResolvesToolTitle(string name, string kind, string title)
    {
        var item = Segment(name);
        Assert.Equal(kind, ToolLabels.Kind(item));
        Assert.Equal(title, ToolLabels.Title(item, "en"));
    }

    [Fact]
    public void ReadFileLivePrefixIsGrammarAwareAndLocalized()
    {
        var item = Segment("file_read", """{"other":{"path":"wrong"},"path":"first\nfolder/fil""");
        Assert.Equal("读取文件", ToolLabels.Title(item, "zh-CN"));
        Assert.Equal("Reading first folder/fil…", ToolLabels.Summary(item, "en"));
        Assert.Equal("Reading…", ToolLabels.Summary(Segment("file_read", """{"other":{"path":"wrong"}"""), "en"));
        Assert.Equal("Reading…", ToolLabels.Summary(Segment("file_read", "not valid"), "en"));
    }

    [Fact]
    public void StreamsSelectionAndEditHints()
    {
        Assert.Equal("Reading…", ToolLabels.Summary(Segment("skill_read", """{"names":["one","two"""), "en"));
        Assert.Equal("Reading 2 files…", ToolLabels.Summary(Segment("skill_read", """{"names":["one","two"]"""), "en"));
        Assert.Equal("Read 2 files", ToolLabels.Summary(Segment("memory_read",
            new { names = new[] { "one", "two" } }, "non-json body"), "en"));
        Assert.Equal("Renamed one to two", ToolLabels.Summary(Segment("skill_edit",
            new { name = "one", operation = "rename", new_name = "two" }, "{}"), "en"));
    }

    [Fact]
    public void HostedToolUsesContentAndStatus()
    {
        var item = JsonSerializer.SerializeToElement(new
        {
            type = "hosted_tool", toolName = "deepseek_search", toolState = "completed",
            toolArgs = """{"query":"query"}""", content = """{"results":[{},{}]}"""
        });
        Assert.Equal("Found 2 results for \"query\"", ToolLabels.Summary(item, "en"));
    }

    [Fact]
    public void HostedProviderSpecificArgumentsAppearInSummary()
    {
        var openAi = JsonSerializer.SerializeToElement(new
        {
            type = "hosted_tool", toolName = "openai_search", toolState = "completed",
            content = """{"action":{"query":"Agora","sources":[{"url":"https://example.org"}]}}"""
        });
        Assert.Equal("OpenAI Search", ToolLabels.Title(openAi, "en"));
        Assert.Equal("Found 1 result for \"Agora\"", ToolLabels.Summary(openAi, "en"));
        var gemini = JsonSerializer.SerializeToElement(new
        {
            type = "hosted_tool", toolName = "gemini_google_search", toolState = "completed",
            content = """{"grounding":{"webSearchQueries":["a","b"],"groundingChunks":[{},{}]}}"""
        });
        Assert.Equal("Found 2 results for \"a · b\"", ToolLabels.Summary(gemini, "en"));
    }

    [Fact]
    public void DamagedStoredArgumentsDoNotBreakRendering()
    {
        var item = Segment("file_read", """{"path":"\uD800"}""", new { content = "data" });
        Assert.Equal("Read file", ToolLabels.Summary(item, "en"));
    }

    [Fact]
    public void StructuredDataDeterminesSemanticCount()
    {
        var item = JsonSerializer.SerializeToElement(new
        {
            toolName = "web_search", toolArgs = """{"query":"Earth"}""", toolResult = "text",
            toolStructuredResult = """{"results":[{"title":"A"}]}"""
        });
        Assert.Equal("Found 1 result for \"Earth\"", ToolLabels.Summary(item, "en"));
        var empty = Segment("web_search", new { query = "Earth" }, new { error = "no_results" }, "failed");
        Assert.Equal("EMPTY", ToolLabels.State(empty));
        Assert.Equal("No result found for 'Earth'", ToolLabels.Summary(empty, "en"));
        Assert.Equal("Looked through 1 saved memory", ToolLabels.Summary(
            Segment("memory_list", null, """{"files":[{}]}"""), "en"));
        Assert.Equal("Answered 1 of 2 questions", ToolLabels.Summary(
            Segment("ask_user", null, """{"answers":[{"answered":true},{"answered":false}]}"""), "en"));
    }

    [Fact]
    public void FailedResultsTakePrecedenceOverEmptyPayloads()
    {
        var item = Segment("file_read", new { path = "a" }, new { error = "io_error",
            message = "Error executing tool 'file_read': Error: file\n  missing." });
        Assert.Equal("FAILED", ToolLabels.State(item));
        Assert.Equal("File missing", ToolLabels.Summary(item, "en"));
        Assert.Equal("Claim denied by user", ToolLabels.Summary(
            Segment("phone_claim", null, new { error = "claim_denied" }), "en"));
    }

    [Fact]
    public void ShellDetailAndCapsuleHaveDistinctStatusText()
    {
        var item = Segment("execute_shell_command", null, new { exit_code = 2 });
        Assert.Equal("COMPLETED", ToolLabels.State(item));
        Assert.Equal("Command returned 2", ToolLabels.Summary(item, "en"));
        Assert.Equal("Returned 2", ToolLabels.ShellExecutionSummary(item, "en"));
        var pending = Segment("shell_job_wait", null, new { job_id = "j", timed_out = true, result = new { state = "running" } });
        Assert.Equal("BACKGROUND_RUNNING", ToolLabels.State(pending));
        Assert.False(ToolLabels.Resolve(pending).IsActive);
        Assert.Equal("Running in background", ToolLabels.Summary(pending, "en"));
        var expired = Segment("shell_exec", null, new { state = "timed_out", failed = true });
        Assert.Equal("Timeout", ToolLabels.Summary(expired, "en"));
    }

    [Fact]
    public void RequiresMatchingTransferReceiptBeforeClaimingSuccess()
    {
        var receipt = new
        {
            ok = true, status = "copied", bytes = 12, source_server = "A", source_path = "a",
            destination_server = "B", destination_path = "b", source_sha256 = new string('a', 64),
            destination_sha256 = new string('A', 64)
        };
        Assert.Equal("Transferred A:a → B:b (12 bytes)", ToolLabels.Summary(Segment("file_transfer", null, receipt), "en"));
        var invalid = Segment("file_transfer", null, receipt with { destination_sha256 = new string('b', 64) });
        Assert.Equal("FAILED", ToolLabels.State(invalid));
        Assert.Equal("File transfer completion could not be confirmed", ToolLabels.Summary(invalid, "en"));
    }

    [Fact]
    public void ActiveRemoteShellRetainsArgumentBoundaries()
    {
        var item = JsonSerializer.SerializeToElement(new
        {
            remoteToolSource = "filo", toolName = "functions.exec_command", toolState = "running",
            toolArgs = """{"cmd":["echo","hello world"]}"""
        });
        Assert.Equal("Executing: echo \"hello world\"…", ToolLabels.Summary(item, "en"));
    }

    [Fact]
    public void StandInRestoresOnlyOriginalDisplayFields()
    {
        var item = Segment("agora_malformed_tool_call", new { original_name = "file_read", original_arguments = "{" });
        Assert.Equal("Read File", ToolLabels.Title(item, "en"));
        Assert.Equal("{", ToolLabels.Resolve(item).RawArguments);
        Assert.Equal("agora_malformed_tool_call", item.GetProperty("toolName").GetString());
    }
}
