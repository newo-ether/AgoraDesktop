using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public static class LocalShellTools
{
    public const string ServerName = "Local Windows";
    public static AgentToolRegistry Create(LocalShellJobs jobs, ShellConfirmationController confirmation,
        string conversationId, Func<bool> enabled)
    {
        AgentTool Tool(string name, string description, string properties, string required,
            Func<JsonElement, CancellationToken, Task<object>> execute) => new(name, description,
            new JsonObjectPayload("{\"type\":\"object\",\"properties\":{" + properties + "},\"required\":[" + required +
                "],\"additionalProperties\":false}"), async (args, token) =>
            {
                if (!enabled()) return new AgentToolResult("Local Shell access is disabled.", true);
                if (args.TryGetProperty("server", out var server) && server.GetString() != ServerName)
                    return new AgentToolResult("Unknown local Shell server.", true);
                return new AgentToolResult(JsonSerializer.Serialize(await execute(args, token).ConfigureAwait(false)));
            });
        const string serverProperty = "\"server\":{\"type\":\"string\",\"enum\":[\"Local Windows\"]}";
        const string jobProperty = "\"job_id\":{\"type\":\"string\"}";
        const string waitProperty = "\"timeout_ms\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":295000}";
        static int Budget(JsonElement args) => args.TryGetProperty("timeout_ms", out var wait) ? wait.GetInt32() : 10000;
        static string Text(JsonElement args, string key) => args.GetProperty(key).GetString()
            ?? throw new ArgumentException("A required Shell field is null.");
        return new AgentToolRegistry([
            Tool("list_shells", "List local ordinary-user Shell servers.", "", "", (_, _) =>
                Task.FromResult<object>(new[] { new { name = ServerName, shell = "Windows PowerShell", identity = "current user; no elevation" } })),
            Tool("execute_shell_command", "Run PowerShell as the current user. An expired wait leaves the same job running; use wait_for_job, not a duplicate command.",
                serverProperty + ",\"command\":{\"type\":\"string\"},\"workdir\":{\"type\":\"string\"}," + waitProperty +
                ",\"background\":{\"type\":\"boolean\"}", "\"server\",\"command\",\"workdir\",\"timeout_ms\"", async (args, token) =>
                {
                    var command = Text(args, "command");
                    var workdir = Text(args, "workdir");
                    if (!await confirmation.ConfirmAsync(conversationId, ServerName, workdir + "\n" + command, token).ConfigureAwait(false))
                        return new { denied = true, message = "Shell command was refused; no process was started." };
                    if (!enabled()) return new { denied = true, message = "Local Shell access was disabled." };
                    return await jobs.ExecuteAsync(command, workdir, Budget(args),
                        args.TryGetProperty("background", out var background) && background.GetBoolean(), token).ConfigureAwait(false);
                }),
            Tool("list_shell_jobs", "List current and archived local Shell jobs. Interrupted jobs are not restarted.", serverProperty, "\"server\"",
                (_, _) => Task.FromResult<object>(jobs.List())),
            Tool("get_shell_job", "Read bounded current Shell job output without waiting.", serverProperty + "," + jobProperty,
                "\"server\",\"job_id\"", (args, _) => Task.FromResult<object>(jobs.Get(Text(args, "job_id")))),
            Tool("wait_for_job", "Wait on the same Shell job for at most 295000 ms. Expiry does not stop or restart it.",
                serverProperty + "," + jobProperty + "," + waitProperty, "\"server\",\"job_id\",\"timeout_ms\"",
                async (args, token) => await jobs.WaitAsync(Text(args, "job_id"), Budget(args), token).ConfigureAwait(false)),
            Tool("stop_shell_job", "Stop the selected local Shell process tree.", serverProperty + "," + jobProperty,
                "\"server\",\"job_id\"", async (args, token) =>
                {
                    var id = Text(args, "job_id");
                    if (!await confirmation.ConfirmAsync(conversationId, ServerName, "Stop Shell job " + id, token).ConfigureAwait(false))
                        return new { denied = true };
                    if (!enabled()) return new { denied = true };
                    return await jobs.StopAsync(id, token).ConfigureAwait(false);
                })
        ]);
    }
}
