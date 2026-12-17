using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agora.Execution;

public static partial class ToolLabels
{
    private const string Malformed = "agora_malformed_tool_call";

    private static string Canonical(string name) => name switch
    {
        "search_conversations" => "conversation_search",
        "list_conversations" => "conversation_list",
        "read_conversation" => "conversation_read",
        "gemini_google_search" => "google_search",
        "gemini_code_execution" => "code_execution",
        "imageGeneration" => "image_generate",
        _ => BuiltInToolNames.Canonical(name)
    };

    private static string ProtocolName(JsonElement segment) =>
        Text(segment, "toolName") ?? Text(Field(segment, "toolCall"), "name") ?? "";

    private static string? RawArgs(JsonElement segment) =>
        Payload(segment, "toolArgs") ?? Payload(Field(segment, "toolCall"), "arguments");

    private static string NameOf(JsonElement segment)
    {
        string name = ProtocolName(segment);
        if (Text(segment, "remoteToolSource") == null) return Canonical(name);
        return name is "image_generation" or "image_generation_call" or "imageGeneration" ? "image_generate" : name;
    }

    public static string Name(JsonElement segment)
    {
        var name = NameOf(segment);
        if (name != Malformed) return name;
        return NotBlank(Text(Parse(RawArgs(segment)), "original_name")) ?? name;
    }

    private static string KindOf(string name) => Canonical(name) switch
    {
        "memory_list" => "MEMORY_LIST",
        "memory_read" or "active_memory_read" => "MEMORY_READ",
        "memory_create" => "MEMORY_CREATE",
        "memory_edit" => "MEMORY_EDIT",
        "memory_delete" => "MEMORY_DELETE",
        "active_memory_update" => "MEMORY_UPDATE_ACTIVE",
        "skill_list" => "SKILL_LIST",
        "skill_read" => "SKILL_READ",
        "skill_create" => "SKILL_CREATE",
        "skill_edit" => "SKILL_EDIT",
        "skill_delete" => "SKILL_DELETE",
        "web_search" or "openai_search" or "deepseek_search" or "google_search" => "WEB_SEARCH",
        "web_fetch" => "WEB_FETCH",
        "conversation_search" => "CONVERSATION_SEARCH",
        "conversation_list" => "CONVERSATION_LIST",
        "conversation_read" => "CONVERSATION_READ",
        "shell_list" => "SHELL_LIST",
        "shell_exec" => "SHELL_EXECUTE",
        "shell_job_list" => "SHELL_JOB_LIST",
        "shell_job_get" => "SHELL_JOB_GET",
        "shell_job_wait" => "SHELL_JOB_WAIT",
        "shell_job_stop" => "SHELL_JOB_STOP",
        "file_read" => "FILE_READ",
        "file_write" => "FILE_WRITE",
        "file_transfer" => "FILE_TRANSFER",
        "file_edit" or "file_multi_edit" => "FILE_EDIT",
        "file_glob" => "FILE_GLOB",
        "file_grep" => "FILE_GREP",
        "file_view_image" => "IMAGE_VIEW",
        "image_generate" => "IMAGE_GENERATE",
        "task_create" => "TASK_CREATE",
        "task_list" => "TASK_LIST",
        "task_delete" => "TASK_DELETE",
        "loop_start" => "LOOP_START",
        "loop_stop" => "LOOP_STOP",
        "phone_claim" or "phone_release" or "phone_screenshot" or "phone_ui_tree" or "phone_tap" or
            "phone_long_press" or "phone_swipe" or "phone_type" or "phone_key" or "phone_app_launch" or "phone_app_list" => "PHONE",
        "ask_user" => "ASK_USER",
        "todo_read" => "TODO_READ",
        "todo_update" => "TODO_UPDATE",
        "agent_spawn" => "SUBAGENT_SPAWN",
        "agent_send_message" => "SUBAGENT_SEND",
        "agent_wait" => "SUBAGENT_WAIT",
        "agent_list" => "SUBAGENT_LIST",
        "agent_stop" => "SUBAGENT_STOP",
        "agent_delete" => "SUBAGENT_DELETE",
        "mcp_list_servers" => "MCP_LIST",
        "mcp_search_tools" => "MCP_SEARCH",
        var value when value.StartsWith("mcp_", StringComparison.Ordinal) => "MCP",
        _ => "UNKNOWN"
    };

    private static bool RemoteShell(JsonElement segment, string name)
    {
        if (Text(segment, "remoteToolSource") is not ("filo" or "codex-desktop" or "codex-cli" or "claude-desktop" or "claude-cli"))
            return false;
        if (name.StartsWith("functions.", StringComparison.Ordinal) || name.StartsWith("functions/", StringComparison.Ordinal))
            name = name[10..];
        return name is "Bash" or "PowerShell" or "shell" or "exec_command" or "shell_command" or "execute_shell_command";
    }

    public static string Kind(JsonElement segment)
    {
        string name = NameOf(segment);
        return RemoteShell(segment, name) ? "SHELL_EXECUTE" : KindOf(name);
    }

    private static string Words(string value, bool mcp = false)
    {
        var words = mcp ? Regex.Split(value.Trim(), @"[\s._-]+") : value.Split('_');
        var title = string.Join(' ', words.Select(word => word.Length == 0 ? "" :
            char.ToUpperInvariant(word[0]) + word[1..]));
        return Regex.Replace(title, @"(?<=/)\p{Ll}", m => m.Value.ToUpperInvariant());
    }

    public static string Title(JsonElement segment, string language)
    {
        var name = Canonical(Name(segment));
        var kind = KindOf(name);
        if (kind == "MCP" && NameOf(segment) != Malformed)
        {
            var remoteName = NotBlank(Text(segment, "toolDisplayName")) ??
                Regex.Match(name, @"^mcp_[A-Za-z0-9]+_(.+)_[0-9a-fA-F]{6}$").Groups[1].Value;
            return NotBlank(Words(remoteName, true)) ?? "MCP";
        }

        string? key = kind switch
        {
            "MEMORY_LIST" => "tool_look_up_memories",
            "MEMORY_CREATE" => "tool_add_memory",
            "MEMORY_EDIT" => "tool_edit_memory",
            "MEMORY_DELETE" => "tool_delete_memory",
            "MEMORY_UPDATE_ACTIVE" => "tool_update_active_memory",
            "SKILL_LIST" => "tool_list_skills",
            "SKILL_READ" => "tool_read_skill",
            "SKILL_CREATE" => "tool_create_skill",
            "SKILL_EDIT" => "tool_edit_skill",
            "SKILL_DELETE" => "tool_delete_skill",
            "WEB_FETCH" => "tool_web_fetch",
            "CONVERSATION_SEARCH" => "tool_search_conversations",
            "CONVERSATION_LIST" => "tool_list_conversations",
            "CONVERSATION_READ" => "tool_read_conversation",
            "SHELL_LIST" => "tool_list_shells",
            "SHELL_EXECUTE" => "tool_execute_shell",
            "SHELL_JOB_LIST" => "tool_shell_jobs",
            "SHELL_JOB_GET" => "tool_shell_job",
            "SHELL_JOB_WAIT" => "tool_wait_for_job",
            "SHELL_JOB_STOP" => "tool_stop_shell_job",
            "FILE_READ" => "tool_file_read",
            "FILE_WRITE" => "tool_file_write",
            "FILE_TRANSFER" => "tool_file_transfer",
            "FILE_EDIT" => "tool_file_edit",
            "FILE_GLOB" => "tool_file_glob",
            "FILE_GREP" => "tool_file_grep",
            "IMAGE_VIEW" => "tool_view_image",
            "IMAGE_GENERATE" => "tool_generate_image",
            "TASK_CREATE" => "tool_create_task",
            "TASK_LIST" => "tool_list_tasks",
            "TASK_DELETE" => "tool_delete_task",
            "LOOP_START" => "tool_start_loop",
            "LOOP_STOP" => "tool_stop_loop",
            "ASK_USER" => "tool_ask_user",
            "TODO_READ" => "tool_read_todo",
            "TODO_UPDATE" => "tool_update_todo",
            "SUBAGENT_SPAWN" => "tool_spawn_agent",
            "SUBAGENT_SEND" => "tool_send_agent_message",
            "SUBAGENT_WAIT" => "tool_wait_agents",
            "SUBAGENT_LIST" => "tool_list_agents",
            "SUBAGENT_STOP" => "tool_stop_agent",
            "SUBAGENT_DELETE" => "tool_delete_agent",
            "MCP_LIST" => "tool_list_mcp_servers",
            "MCP_SEARCH" => "tool_search_mcp_tools",
            "MEMORY_READ" => name == "active_memory_read" ? "tool_read_active_memory" : "tool_read_memory",
            "PHONE" => name,
            "WEB_SEARCH" => name == "web_search" ? "tool_web_search" : name,
            _ => name == "code_execution" ? name : null
        };
        return key == null ? Words(NotBlank(name) ?? ToolStrings.Get(language, "tool_context")) : ToolStrings.Get(language, key);
    }
}
