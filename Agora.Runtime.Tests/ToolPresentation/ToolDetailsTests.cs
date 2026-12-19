using System.Text.Json;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests.ToolPresentation;

public sealed class ToolDetailsTests
{
    private static JsonElement Detail(string name, object? args = null, object? result = null,
        string state = "succeeded", string language = "en") => Project(new
        {
            type = "tool", toolName = name, toolState = state,
            toolArgs = JsonSerializer.Serialize(args ?? new { }),
            toolResult = result == null ? null : result as string ?? JsonSerializer.Serialize(result)
        }, language);

    private static JsonElement Project(object segment, string language = "en") =>
        ToolDetails.Project(JsonSerializer.SerializeToElement(segment), language);

    [Fact]
    public void ImagesPreserveOrdinalsAndExposeNoLocalHandles()
    {
        var detail = Project(new
        {
            type = "tool", toolName = "image_generate", toolState = "succeeded", toolResult = "ok",
            toolImages = new object[]
            {
                new { path = " " }, new { path = "private.png", width = 500, height = 400 },
                new { path = "", unavailable = true }
            }
        });

        Assert.True(detail.GetProperty("squareCrop").GetBoolean());
        Assert.DoesNotContain("private.png", detail.ToString());
        var images = detail.GetProperty("images");
        Assert.Equal(2, images.GetArrayLength());
        Assert.Equal(1, images[0].GetProperty("index").GetInt32());
        Assert.Equal(500, images[0].GetProperty("width").GetInt32());
        Assert.Equal(2, images[1].GetProperty("index").GetInt32());
        Assert.True(images[1].GetProperty("unavailable").GetBoolean());
    }

    [Fact]
    public void ShellSeparatesCommandAndJobMetadata()
    {
        var d = Detail("shell_exec", new { command = "echo hello", description = "greet" },
            new { server = "local", result = new { job_id = "id123", description = "greet", state = "completed",
                stdout = "hello", stderr = "warning", exit_code = 0 } });
        Assert.Equal("echo hello", d.GetProperty("codeArgument").GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, d.GetProperty("codeArgument").GetProperty("rows").ValueKind);
        Assert.DoesNotContain("command", d.GetProperty("arguments").ToString());
        var body = d.GetProperty("body");
        Assert.Equal("shell", body.GetProperty("type").GetString());
        Assert.Equal("hello\nwarning", body.GetProperty("output").GetString());
        Assert.Contains("id123", body.GetProperty("metadata").ToString());
        Assert.DoesNotContain("greet", body.GetProperty("metadata").ToString());
    }

    [Fact]
    public void ShellUsesLiveOutputBeforeResultArrives()
    {
        var d = Project(new { type = "tool", toolName = "shell_exec", toolState = "running",
            content = "in progress", toolArgs = """{"command":"build"}""" });
        Assert.Equal("in progress", d.GetProperty("body").GetProperty("output").GetString());
        Assert.Equal("build", d.GetProperty("codeArgument").GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("calling", "active")]
    [InlineData("running", "active")]
    [InlineData("stopped", "stopped")]
    [InlineData("failed", "failed")]
    public void PreserveArgumentsForPendingAndUnsuccessfulTools(string state, string expected)
    {
        var d = Detail("file_read", new { path = "notes.md" }, state == "failed" ? "missing" : null, state);
        Assert.Contains("notes.md", d.GetProperty("arguments").ToString());
        Assert.Equal(expected, d.GetProperty("body").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("file_write")]
    [InlineData("skill_create")]
    [InlineData("memory_create")]
    public void NumberedContentIsNotRepeatedInsideArguments(string name)
    {
        var d = Detail(name, new { path = "notes.md", content = "first\r\nsecond\n" }, "ok");
        var rows = d.GetProperty("codeArgument").GetProperty("rows");
        Assert.Equal(2, rows.GetArrayLength());
        Assert.Equal("first", rows[0].GetProperty("text").GetString());
        Assert.Equal(2, rows[1].GetProperty("number").GetInt32());
        Assert.Contains("notes.md", d.GetProperty("arguments").ToString());
        Assert.DoesNotContain("second", d.GetProperty("arguments").ToString());
    }

    [Fact]
    public void FileReadDisplaysSourceLineNumbersAndTruncationContinuation()
    {
        var body = Detail("file_read", result: new { path = "src/setup.kt", lines = 2, start_line = 17,
            content = "17\ta\n18\tb", truncated = true, next_start_line = 19 }).GetProperty("body");
        Assert.Equal("file", body.GetProperty("type").GetString());
        Assert.Equal("setup.kt", body.GetProperty("path").GetProperty("name").GetString());
        Assert.Equal(17, body.GetProperty("lines")[0].GetProperty("number").GetInt32());
        Assert.Equal("b", body.GetProperty("lines")[1].GetProperty("text").GetString());
        Assert.Contains("19", body.GetProperty("truncationText").GetString());

        var legacy = Detail("file_read", result: new { path = "a", offset = 10, content = "中", truncated = true })
            .GetProperty("body");
        Assert.Equal(JsonValueKind.Null, legacy.GetProperty("lines").ValueKind);
        Assert.Contains("13", legacy.GetProperty("truncationText").GetString());
    }

    [Fact]
    public void GlobRetainsOnlyRelativeDirectoryForChildren()
    {
        var d = Detail("file_glob", new { path = @"C:\src" }, new { files = new[] { @"C:\src\pkg\a.cs", @"C:\src2\b.cs" } });
        var paths = d.GetProperty("body").GetProperty("values");
        Assert.Equal("pkg", paths[0].GetProperty("directory").GetString());
        Assert.Equal(@"C:\src2", paths[1].GetProperty("directory").GetString());
    }

    [Fact]
    public void GrepMergesContextAndComputesHighlightsAfterDedentingInUtf16()
    {
        var d = Detail("file_grep", new { pattern = "foo", case_insensitive = true }, new { matches = new object[]
        {
            new { path = "a", line = 2, content = "  🚀FOO", before = new[] { "  top" }, after = new[] { "  foo" } },
            new { path = "a", line = 3, content = "  foo" },
            new { path = "a", line = 7, content = "  foo" }
        } });
        var rows = d.GetProperty("body").GetProperty("groups")[0].GetProperty("rows");
        Assert.Equal(5, rows.GetArrayLength());
        Assert.True(rows[0].GetProperty("context").GetBoolean());
        Assert.Equal("🚀FOO", rows[1].GetProperty("text").GetString());
        Assert.Equal("[[2,5]]", rows[1].GetProperty("highlights").GetRawText());
        Assert.False(rows[2].GetProperty("context").GetBoolean());
        Assert.True(rows[3].GetProperty("gap").GetBoolean());
    }

    [Fact]
    public void GrepShowsMatchesEvenWhenPatternIsInvalid()
    {
        var d = Detail("file_grep", new { pattern = "[" }, new { matches = new[] { new { content = "example" } } });
        var row = d.GetProperty("body").GetProperty("groups")[0].GetProperty("rows")[0];
        Assert.Equal("example", row.GetProperty("text").GetString());
        Assert.Equal(0, row.GetProperty("highlights").GetArrayLength());
    }

    [Fact]
    public void MultiEditDiffAvoidsDuplicatingRawArguments()
    {
        var d = Detail("file_multi_edit", new { path = "a", edits = new object[]
        {
            new { old_string = "top\nbefore\nend", new_string = "top\nafter\nend", replace_all = true },
            new { old_string = "x", new_string = "" }
        } }, "ok");
        Assert.Equal(JsonValueKind.Null, d.GetProperty("arguments").ValueKind);
        var hunks = d.GetProperty("body").GetProperty("hunks");
        Assert.Equal(2, hunks.GetArrayLength());
        Assert.True(hunks[0].GetProperty("replaceAll").GetBoolean());
        Assert.Equal(new[] { "context", "removed", "added", "context" },
            hunks[0].GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("kind").GetString()));
        Assert.Equal(2, hunks[1].GetProperty("index").GetInt32());
    }

    [Fact]
    public void ActiveMemoryUsesNumberedReadAndPatchViews()
    {
        var read = Detail("active_memory_read", result: "rule\nrule2").GetProperty("body");
        Assert.Equal(JsonValueKind.Null, read.GetProperty("path").ValueKind);
        Assert.Equal(2, read.GetProperty("lines").GetArrayLength());
        var edit = Detail("active_memory_update", new { mode = "patch", old_string = "remove" }, "ok");
        Assert.Equal("edit", edit.GetProperty("body").GetProperty("type").GetString());
    }

    [Fact]
    public void WebResultsKeepUnsafeUrlsVisibleButInert()
    {
        var d = Detail("web_search", new { query = "test" }, new { results = new[]
        {
            new { title = "safe", url = "https://example.org/", snippet = "note" },
            new { title = "unsafe", url = "javascript:alert(1)", snippet = "warning" }
        } });
        var results = d.GetProperty("body").GetProperty("results");
        Assert.Equal("https://example.org/", results[0].GetProperty("safeUrl").GetString());
        Assert.Equal("javascript:alert(1)", results[1].GetProperty("url").GetString());
        Assert.Equal(JsonValueKind.Null, results[1].GetProperty("safeUrl").ValueKind);
    }

    [Fact]
    public void HostedSearchProjectsProviderSourceList()
    {
        var d = Project(new { type = "hosted_tool", toolName = "openai_search", toolState = "completed",
            content = """{"action":{"sources":[{"url":"https://example.org/"}]}}""" });
        var result = d.GetProperty("body").GetProperty("results")[0];
        Assert.Equal("https://example.org/", result.GetProperty("safeUrl").GetString());
    }

    [Fact]
    public void HostedSearchShowsProviderAndCodeExecutionNormalizes()
    {
        var google = Project(new { type = "hosted_tool", toolName = "gemini_google_search", toolState = "completed",
            content = """{"grounding":{"webSearchQueries":["a"],"groundingChunks":[{"web":{"uri":"https://example.org/"}}]}}""" });
        Assert.Equal("Provider: Google", google.GetProperty("searchProvider").GetString());
        var deepseek = Project(new { type = "hosted_tool", toolName = "deepseek_search", toolState = "completed",
            content = """{"provider":"DeepSeek","results":[{"url":"https://example.org/"}]}""" });
        Assert.Equal("Provider: DeepSeek", deepseek.GetProperty("searchProvider").GetString());
        var code = Project(new { type = "hosted_tool", toolName = "gemini_code_execution", toolState = "completed",
            content = """{"id":"gemini_code","status":"completed","code":{"language":"PYTHON","code":"print(1)"},"result":{"outcome":"OUTCOME_OK","output":"1\n"}}""" });
        Assert.Contains("print(1)", code.GetProperty("arguments").ToString());
        var body = code.GetProperty("body");
        Assert.Equal("documents", body.GetProperty("type").GetString());
        Assert.Contains("OUTCOME_OK", body.GetProperty("values")[0].ToString());
    }

    [Theory]
    [InlineData("succeeded")]
    [InlineData("failed")]
    public void McpRetainsStructuredAndTextualContent(string state)
    {
        var d = Project(new { type = "tool", toolName = "mcp_demo", toolState = state, toolResult = "fallback",
            toolResultText = "comment", toolStructuredResult = """{"key":123}""" });
        var body = d.GetProperty("body");
        if (state == "failed")
        {
            Assert.Equal("failed", body.GetProperty("type").GetString());
            Assert.Contains("123", d.GetProperty("supplemental").ToString());
        }
        else
        {
            Assert.Equal("documents", body.GetProperty("type").GetString());
            Assert.Equal("comment", body.GetProperty("values")[0].GetProperty("text").GetString());
            Assert.Contains("123", body.GetProperty("values")[1].ToString());
        }
    }

    [Fact]
    public void UnavailableImageRemainsVisibleAsFallback()
    {
        var segment = JsonSerializer.SerializeToElement(new { type = "tool", toolName = "file_view_image",
            toolImages = new[] { new { path = "missing.png" } } });
        var d = ToolDetails.Project(segment, "en", _ => false);
        Assert.True(d.GetProperty("images")[0].GetProperty("unavailable").GetBoolean());
        Assert.False(d.GetProperty("squareCrop").GetBoolean());
    }

    private static JsonElement Remote(string name, object args, string result) =>
        Project(new { type = "tool", remoteToolSource = "filo", toolName = name,
            toolArgs = JsonSerializer.Serialize(args), toolResult = result, toolState = "succeeded" });

    [Fact]
    public void RemotePatchRequiresCompleteProtocolBoundaries()
    {
        const string patch = "*** Begin Patch\n*** Update File: main\n*** Move to: new\n@@\n-foo\n+bar\n*** Add File: a\n+hello\n";
        var invalid = Remote("apply_patch", patch, "ok");
        Assert.Equal("UNKNOWN", invalid.GetProperty("kind").GetString());
        var d = Remote("functions.apply_patch", patch + "*** End Patch", "ok");
        var files = d.GetProperty("body").GetProperty("files");
        Assert.Equal("Move", files[0].GetProperty("operationLabel").GetString());
        Assert.Equal("Add", files[1].GetProperty("operationLabel").GetString());
        Assert.Equal("new", files[0].GetProperty("moveTo").GetProperty("name").GetString());
        Assert.Equal("hello", files[1].GetProperty("hunks")[0].GetProperty("lines")[0].GetProperty("text").GetString());
    }

    [Fact]
    public void RemoteChangesDistinguishLiteralAndUnifiedDiffs()
    {
        var d = Remote("file_edit", new { changes = new[]
        {
            new { kind = "add", path = "new", diff = "+literal" },
            new { kind = "update", path = "old", diff = "--- old\n+++ old\n@@ -1 +1 @@\n-before\n+after" }
        } }, "done");
        var files = d.GetProperty("body").GetProperty("files");
        Assert.Equal("+literal", files[0].GetProperty("hunks")[0].GetProperty("lines")[0].GetProperty("text").GetString());
        Assert.Equal("after", files[1].GetProperty("hunks")[0].GetProperty("lines")[1].GetProperty("text").GetString());
    }

    [Fact]
    public void RemoteShellSplitsCommandAndProtocolHeader()
    {
        var d = Remote("functions.exec_command", new { cmd = "echo foo", timeout = 2 },
            "Process exited with code 0\nOutput:\nfoo");
        Assert.Equal("foo", d.GetProperty("body").GetProperty("output").GetString());
        Assert.Equal("echo foo", d.GetProperty("codeArgument").GetProperty("text").GetString());
        Assert.Contains("timeout", d.GetProperty("arguments").ToString());
        Assert.Contains("Process exited", d.GetProperty("supplemental").ToString());
    }

    [Fact]
    public void RemoteReadRecognizesOnlyConsecutiveLineNumbers()
    {
        var args = new { file_path = "file" };
        var d = Remote("Read", args, "3→a\n4→b");
        Assert.Equal(3, d.GetProperty("body").GetProperty("lines")[0].GetProperty("number").GetInt32());
        var raw = Remote("Read", args, "3→a\n7→b");
        Assert.Equal(JsonValueKind.Null, raw.GetProperty("body").GetProperty("lines").ValueKind);
    }
}
