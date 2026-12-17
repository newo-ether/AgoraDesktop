namespace Agora.Execution;

// Matches Android BuiltInToolNames for the desktop tool set. Resolve old calls only
// at dispatch so the original provider call, saved history and user prompts stay intact.
internal static class BuiltInToolNames
{
    internal static string Canonical(string name) => name switch
    {
        "read_memory_file" => "memory_read",
        "list_memory_files" => "memory_list",
        "create_memory_file" => "memory_create",
        "edit_memory_file" => "memory_edit",
        "delete_memory_file" => "memory_delete",
        "read_active_memory" => "active_memory_read",
        "update_active_memory" => "active_memory_update",
        "list_skill_files" => "skill_list",
        "read_skill_file" => "skill_read",
        "create_skill_file" => "skill_create",
        "edit_skill_file" => "skill_edit",
        "delete_skill_file" => "skill_delete",
        "execute_shell_command" => "shell_exec",
        "list_shells" => "shell_list",
        "list_shell_jobs" => "shell_job_list",
        "get_shell_job" => "shell_job_get",
        "wait_for_job" => "shell_job_wait",
        "stop_shell_job" => "shell_job_stop",
        "create_task" => "task_create",
        "list_tasks" => "task_list",
        "delete_task" => "task_delete",
        "start_loop" => "loop_start",
        "stop_loop" => "loop_stop",
        "read_todo" => "todo_read",
        "update_todo" => "todo_update",
        "view_image" => "file_view_image",
        "spawn_agent" => "agent_spawn",
        "send_agent_message" => "agent_send_message",
        "wait_agents" => "agent_wait",
        "list_agents" => "agent_list",
        "stop_agent" => "agent_stop",
        "delete_agent" => "agent_delete",
        "generate_image" => "image_generate",
        _ => name
    };
}
