using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agora.Execution;

public static partial class ToolLabels
{
    public static string Summary(JsonElement segment, string language) => Summary(Resolve(segment), language);

    public static string Summary(Presentation p, string language)
    {
        string T(string key, params object?[] args) => ToolStrings.Get(language, key, args);
        var subject = p.State is "COMPLETED" or "EMPTY" && p.Kind.StartsWith("SHELL_JOB_", StringComparison.Ordinal)
            ? p.JobId ?? p.Subject : p.Subject;
        string Target(string with, string fallback) => subject == null ? T(fallback) : T(with, subject);
        string Count(string with, string fallback) => p.Count == null ? T(fallback) : T(with, p.Count);

        if (p.State == "FAILED")
        {
            if (p.Name == "phone_claim")
            {
                if (Text(p.Result, "error") == "claim_denied") return T("phone_claim_denied");
                if (Text(p.Result, "error") == "claim_timeout") return T("tool_state_timeout");
            }
            if (FailureReason(p.ErrorMessage) is { } reason) return reason;
            return p.Kind switch
            {
                "MEMORY_READ" when p.Name == "active_memory_read" => T("tool_read_active_memory_failed"),
                "MEMORY_READ" or "SKILL_READ" or "CONVERSATION_READ" or "FILE_READ" =>
                    Target("tool_failed_to_read", "tool_read_failed_default"),
                "MEMORY_CREATE" or "SKILL_CREATE" or "TASK_CREATE" =>
                    Target("tool_failed_to_create", "tool_create_failed_default"),
                "MEMORY_EDIT" or "SKILL_EDIT" or "FILE_EDIT" or "MEMORY_UPDATE_ACTIVE" =>
                    Target("tool_failed_to_update", "tool_update_failed_default"),
                "MEMORY_DELETE" or "SKILL_DELETE" or "TASK_DELETE" =>
                    Target("tool_failed_to_delete", "tool_delete_failed_default"),
                "FILE_TRANSFER" => T(p.Outcome == "invalid_receipt" ? "tool_transfer_unconfirmed" : "tool_transfer_failed"),
                "FILE_WRITE" => Target("tool_failed_to_write", "tool_write_failed_default"),
                "WEB_SEARCH" or "MCP_SEARCH" or "CONVERSATION_SEARCH" or "FILE_GREP" =>
                    Target("tool_failed_to_search", "tool_search_failed"),
                "WEB_FETCH" => Target("tool_failed_to_fetch", "tool_web_fetch_failed"),
                "FILE_GLOB" => Target("tool_failed_to_find", "tool_find_failed_default"),
                "IMAGE_VIEW" => Target("tool_failed_to_view", "tool_view_failed_default"),
                "IMAGE_GENERATE" => T("tool_image_generation_failed"),
                "SHELL_EXECUTE" => T("tool_shell_failed"),
                "SHELL_JOB_GET" or "SHELL_JOB_WAIT" => T("tool_shell_job_read_failed"),
                "SHELL_JOB_STOP" => T("tool_shell_job_stop_failed"),
                "MCP_LIST" => T("tool_list_mcp_servers_failed"),
                "MEMORY_LIST" or "SKILL_LIST" or "CONVERSATION_LIST" or "SHELL_LIST" or "SHELL_JOB_LIST" or
                    "TASK_LIST" or "SUBAGENT_LIST" => T("tool_list_failed_default"),
                "LOOP_START" => T("tool_loop_start_failed"),
                "LOOP_STOP" => T("tool_loop_stop_failed"),
                "ASK_USER" => T("tool_ask_user_failed"),
                "TODO_READ" => T("tool_read_failed_default"),
                "TODO_UPDATE" => T("tool_update_failed_default"),
                "SUBAGENT_SPAWN" => T("tool_create_failed_default"),
                _ => T("tool_call_failed")
            };
        }
        if (p.State == "TIMED_OUT") return T("tool_state_timeout");
        if (p.State == "STOPPED") return T(p.JobState == "interrupted" ? "tool_interrupted" :
            Shell(p.Kind) ? "tool_state_stopped" : "tool_execution_stopped");
        if (p.State == "BACKGROUND_RUNNING") return T("tool_background_job_running_default");

        if (p.Kind == "FILE_TRANSFER")
        {
            string route = string.Join(" → ", new[] { subject, p.Destination }.Where(s => s != null));
            if (p.IsActive) return route.Length == 0
                ? T("tool_transferring_file_default") : T("tool_transferring_file", route);
            if (p.Outcome == "unchanged") return T("tool_transfer_unchanged", route);
            return p.TransferBytes.HasValue
                ? T("tool_transferred_file", route, p.TransferBytes) : T("tool_transfer_unconfirmed");
        }
        if (p.Kind is "MEMORY_EDIT" or "SKILL_EDIT")
        {
            if (p.Operation == "rename")
            {
                string key = p.IsActive ? "tool_renaming_file" : "tool_renamed_file";
                return subject == null || p.Destination == null ? T(key + "_default") : T(key, subject, p.Destination);
            }
            if (p.Operation == "describe")
                return p.IsActive ? Target("tool_describing_file", "tool_describing_file_default") :
                    Target("tool_described_file", "tool_described_file_default");
        }
        if (p.IsActive)
            return p.Kind switch
            {
                "PHONE" => T("phone_running_" + p.Name[6..]),
                "MEMORY_READ" when p.Name == "active_memory_read" => T("tool_reading_active_memory"),
                "MEMORY_READ" or "SKILL_READ" when p.Count > 1 => T("tool_reading_files_count", p.Count),
                "MEMORY_LIST" => T("tool_looking_up_memories"),
                "MEMORY_READ" => Target("tool_reading_memory", "tool_progress_reading"),
                "MEMORY_CREATE" => Target("tool_saving_memory", "tool_progress_saving"),
                "MEMORY_EDIT" => Target("tool_updating_memory", "tool_progress_updating"),
                "MEMORY_DELETE" => Target("tool_removing_memory", "tool_progress_removing"),
                "MEMORY_UPDATE_ACTIVE" => T("tool_updating_active"),
                "SKILL_LIST" => T("tool_listing_skills"),
                "SKILL_READ" => Target("tool_reading_skill_subject", "tool_progress_reading"),
                "SKILL_CREATE" => Target("tool_creating_skill_subject", "tool_progress_creating"),
                "SKILL_EDIT" => Target("tool_editing_skill_subject", "tool_progress_editing"),
                "SKILL_DELETE" => Target("tool_deleting_skill_subject", "tool_progress_deleting"),
                "WEB_SEARCH" => Target("tool_searching_web", "tool_progress_searching"),
                "WEB_FETCH" => Target("tool_web_fetching", "tool_progress_fetching"),
                "CONVERSATION_SEARCH" => Target("tool_searching_for", "tool_progress_searching"),
                "CONVERSATION_LIST" => T("tool_listing_conversations"),
                "CONVERSATION_READ" => Target("tool_reading_conversation_subject", "tool_progress_reading"),
                "SHELL_LIST" => T("tool_listing_shells"),
                "SHELL_EXECUTE" => Target("tool_executing_shell", "tool_progress_executing"),
                "SHELL_JOB_LIST" => T("tool_listing_shell_jobs"),
                "SHELL_JOB_WAIT" => Target("tool_waiting_shell_job", "tool_waiting_shell_job_default"),
                "SHELL_JOB_GET" => Target("tool_reading_shell_job", "tool_progress_reading"),
                "SHELL_JOB_STOP" => Target("tool_stopping_shell_job", "tool_progress_stopping"),
                "FILE_READ" => Target("tool_reading_file", "tool_progress_reading"),
                "FILE_WRITE" => Target("tool_writing_file", "tool_progress_writing"),
                "FILE_EDIT" => Target("tool_editing_file", "tool_progress_editing"),
                "FILE_GLOB" => Target("tool_finding_files", "tool_progress_finding"),
                "FILE_GREP" => Target("tool_searching_file", "tool_progress_searching"),
                "IMAGE_VIEW" => Target("tool_viewing_image", "tool_progress_viewing"),
                "IMAGE_GENERATE" => Target("tool_generating_image_subject", "tool_progress_generating"),
                "TASK_CREATE" => Target("tool_creating_task_subject", "tool_progress_creating"),
                "TASK_LIST" => T("tool_listing_tasks"),
                "TASK_DELETE" => Target("tool_deleting_task_subject", "tool_progress_deleting"),
                "LOOP_START" => T("tool_progress_starting"),
                "LOOP_STOP" => T("tool_progress_stopping"),
                "ASK_USER" => T("tool_waiting_for_answers"),
                "TODO_READ" => T("tool_reading_todo"),
                "TODO_UPDATE" => T("tool_updating_todo"),
                "SUBAGENT_SPAWN" => T("tool_spawning_agent"),
                "SUBAGENT_SEND" => T("tool_sending_agent_message"),
                "SUBAGENT_WAIT" => T("tool_waiting_agents"),
                "SUBAGENT_LIST" => T("tool_listing_agents"),
                "SUBAGENT_STOP" => T("tool_stopping_agent"),
                "SUBAGENT_DELETE" => T("tool_deleting_agent"),
                "MCP_LIST" => T("tool_listing_mcp_servers"),
                "MCP_SEARCH" => Target("tool_searching_mcp_tools_for", "tool_searching_mcp_tools"),
                _ => T("tool_calling_ellipsis")
            };
        if (p.State == "EMPTY")
            return p.Kind switch
            {
                "MEMORY_READ" when p.Name == "active_memory_read" => T("tool_read_active_memory_empty"),
                "MEMORY_READ" or "SKILL_READ" => Target("tool_read_file_empty", "tool_read_content_empty"),
                "CONVERSATION_READ" => T("tool_read_conversation_empty"),
                "MCP_LIST" => T("tool_no_mcp_servers_returned"),
                "MCP_SEARCH" => T("tool_no_mcp_tools"),
                "MEMORY_LIST" => T("tool_no_memories"),
                "SKILL_LIST" => T("tool_no_skills"),
                "WEB_SEARCH" => Target("tool_web_search_no_result", "tool_web_search_no_result_default"),
                "CONVERSATION_SEARCH" => Target("tool_conversation_search_no_result", "tool_conversation_search_no_result_default"),
                "CONVERSATION_LIST" => T("tool_listed_no_conversations"),
                "SHELL_LIST" => T("tool_no_shells"),
                "SHELL_JOB_LIST" => T("tool_no_shell_jobs"),
                "FILE_READ" => Target("tool_read_file_empty", "tool_read_file_empty_default"),
                "FILE_GLOB" => T("tool_found_no_files"),
                "FILE_GREP" => T("tool_found_no_matches"),
                "TASK_LIST" => T("tool_no_tasks"),
                "TODO_READ" => T("tool_todo_empty"),
                "SUBAGENT_LIST" => T("tool_agents_empty"),
                "SUBAGENT_WAIT" => T("tool_agent_results_empty"),
                _ => Summary(p with { State = "COMPLETED" }, language)
            };

        return p.Kind switch
        {
            "PHONE" => T("phone_done_" + p.Name[6..]),
            "MEMORY_READ" when p.Name == "active_memory_read" => T("tool_read_active_memory_success"),
            "MEMORY_READ" or "SKILL_READ" when p.Count > 1 => T("tool_read_files_count", p.Count),
            "WEB_SEARCH" => p.Count == null ? T("tool_web_search_done_default") :
                subject == null ? T("tool_web_search_result_count", p.Count) : T("tool_web_search_done", p.Count, subject),
            "CONVERSATION_SEARCH" => p.Count == null ? T("tool_conversation_search_done_no_count") :
                subject == null ? T("tool_conversation_search_done_default", p.Count) :
                    T("tool_conversation_search_done_for", p.Count, subject),
            "LOOP_STOP" => T(p.Outcome == "already_stopped" ? "tool_loop_already_stopped" : "tool_stopped_loop"),
            "SHELL_EXECUTE" => p.ExitCode != null ? T("tool_shell_returned_code", p.ExitCode) :
                T("tool_shell_execution_completed"),
            "ASK_USER" => p.Outcome switch
            {
                "queued" => Count("tool_questions_queued", "tool_questions_asked"),
                "answered" => T("tool_questions_answered", 1),
                "skipped" => T("tool_questions_skipped", 1),
                "answers" when p.AnsweredCount != null && p.Count != null => p.AnsweredCount == p.Count
                    ? T("tool_questions_answered", p.Count)
                    : p.AnsweredCount == 0 ? T("tool_questions_skipped", p.Count)
                    : T("tool_questions_mixed", p.AnsweredCount, p.Count),
                _ => T("tool_questions_asked")
            },
            "MEMORY_LIST" => Count("tool_lookup_count", "tool_listed_memories_default"),
            "SKILL_LIST" => Count("tool_listed_skills", "tool_listed_skills_default"),
            "SKILL_READ" => Target("tool_read_skill_done", "tool_read_skill_done_default"),
            "SKILL_CREATE" => Target("tool_created_skill", "tool_created_skill_default"),
            "SKILL_EDIT" => Target("tool_edited_skill", "tool_edited_skill_default"),
            "SKILL_DELETE" => Target("tool_deleted_skill", "tool_deleted_skill_default"),
            "MEMORY_READ" => Target("tool_read_memory_name", "tool_read_memory_success"),
            "MEMORY_CREATE" => Target("tool_save_memory_name", "tool_save_memory_default"),
            "MEMORY_EDIT" => Target("tool_edit_memory_name", "tool_edit_memory_default"),
            "MEMORY_DELETE" => Target("tool_delete_memory_name", "tool_delete_memory_default"),
            "MEMORY_UPDATE_ACTIVE" => T("tool_update_active_default"),
            "WEB_FETCH" => Target("tool_web_fetch_done", "tool_web_fetch_done_default"),
            "CONVERSATION_LIST" => Count("tool_listed_conversations", "tool_listed_conversations_default"),
            "CONVERSATION_READ" => Target("tool_read_conversation_done", "tool_read_conversation_done_default"),
            "SHELL_LIST" => Count("tool_shell_list_count", "tool_listed_shells_default"),
            "SHELL_JOB_LIST" => Count("tool_shell_job_count", "tool_listed_shell_jobs_default"),
            "SHELL_JOB_WAIT" => Target("tool_waited_shell_job", "tool_waited_shell_job_default"),
            "SHELL_JOB_GET" => Target("tool_shell_job_status", "tool_shell_job_read_default"),
            "SHELL_JOB_STOP" => Target("tool_stopped_shell_job", "tool_shell_job_stopped_default"),
            "FILE_READ" => Target("tool_read_file_done", "tool_read_file_done_default"),
            "FILE_WRITE" => Target("tool_wrote_file", "tool_wrote_file_default"),
            "FILE_EDIT" => Target("tool_edited_file", "tool_edited_file_default"),
            "FILE_GLOB" => Count("tool_found_files", "tool_found_files_default"),
            "FILE_GREP" => Count("tool_searched_file", "tool_found_matches_default"),
            "IMAGE_VIEW" => Target("tool_viewed_image", "tool_viewed_image_default"),
            "IMAGE_GENERATE" => T("tool_generated_image"),
            "TASK_CREATE" => Target("tool_created_task_subject", "tool_created_task"),
            "TASK_LIST" => Count("tool_listed_task_count", "tool_listed_tasks"),
            "TASK_DELETE" => Target("tool_deleted_task_subject", "tool_deleted_task"),
            "LOOP_START" => T("tool_started_loop"),
            "TODO_READ" => T("tool_read_todo_done"),
            "TODO_UPDATE" => T("tool_updated_todo"),
            "SUBAGENT_SPAWN" => T("tool_spawned_agent"),
            "SUBAGENT_SEND" => T("tool_queued_agent_message"),
            "SUBAGENT_WAIT" => T("tool_waited_agents"),
            "SUBAGENT_LIST" => T("tool_listed_agents"),
            "SUBAGENT_STOP" => T("tool_stopped_agent"),
            "SUBAGENT_DELETE" => T("tool_deleted_agent"),
            "MCP_LIST" => Count("tool_listed_mcp_servers", "tool_listed_mcp_servers_default"),
            "MCP_SEARCH" => Count("tool_found_mcp_tools", "tool_searched_mcp_tools"),
            _ => T("tool_done")
        };
    }

    public static string ShellExecutionSummary(JsonElement segment, string language) =>
        ShellExecutionSummary(Resolve(segment), language);

    public static string ShellExecutionSummary(Presentation p, string language)
    {
        if (p.IsActive) return ToolStrings.Get(language, "tool_state_executing");
        if (p.State is "BACKGROUND_RUNNING" or "STOPPED" or "TIMED_OUT") return Summary(p, language);
        if (p.ExitCode != null) return ToolStrings.Get(language, "tool_shell_detail_returned_code", p.ExitCode);
        return ToolStrings.Get(language, p.State == "FAILED" ? "tool_state_failed" : "tool_shell_detail_executed");
    }

    private static string? FailureReason(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        var reason = Regex.Replace(message.Trim(), @"^(?:Error executing tool '[^']+':\s*)?(?:Error:\s*)?",
            "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        reason = Regex.Replace(reason, @"\s+", " ").Trim();
        if (reason.EndsWith('.')) reason = reason[..^1];
        if (reason.Length == 0 || reason.Equals("error", StringComparison.OrdinalIgnoreCase)) return null;
        string first = reason.Split(' ', 2)[0];
        if (first.All(char.IsLetter) && !first.Skip(1).Any(char.IsUpper))
            reason = char.ToUpperInvariant(reason[0]) + reason[1..];
        return reason.Length <= 160 ? reason : reason[..(char.IsHighSurrogate(reason[158]) ? 158 : 159)] + "…";
    }
}
