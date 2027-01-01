namespace Agora.Execution;

public static class AccountPresentation
{
    // Provider diagnostics and display names are data, never arbitrary UI lookup keys.
    public static string Error(string language, string message) => message switch
    {
        "Sign-in failed" => ToolStrings.Get(language, "provider_login_failed"),
        "Sign-in timed out" => ToolStrings.Get(language, "provider_login_timeout"),
        "ChatGPT sign-in was cancelled" => ToolStrings.Get(language, "provider_login_cancelled"),
        "Sign-in state mismatch" => ToolStrings.Get(language, "provider_login_state"),
        "A different ChatGPT account signed in; sign out first" => ToolStrings.Get(language, "provider_login_different"),
        "ChatGPT plan use was not granted. Enable it for this agent and sign in again." => ToolStrings.Get(language, "provider_login_permission"),
        "DeepSeek sign-in was rejected" => ToolStrings.Get(language, "provider_login_rejected"),
        "DeepSeek sign-in response is empty" => ToolStrings.Get(language, "provider_login_empty"),
        "DeepSeek returned an unexpected sign-in page" => ToolStrings.Get(language, "provider_login_page"),
        "ChatGPT session ended; sign in again" => ToolStrings.Get(language, "provider_login_expired", "ChatGPT"),
        "DeepSeek session ended; sign in again" => ToolStrings.Get(language, "provider_login_expired", "DeepSeek"),
        "OpenCode sign-in failed. Please try again." => ToolStrings.Get(language, "opencode_sign_in_failed"),
        "OpenCode authorization expired. Sign in again." => ToolStrings.Get(language, "opencode_sign_in_expired"),
        "OpenCode sign-out failed. Please try again." => ToolStrings.Get(language, "opencode_sign_out_failed"),
        _ when System.Text.RegularExpressions.Regex.IsMatch(message, @"^DeepSeek sign-in failed \(HTTP [0-9]{3}\)$") =>
            "DeepSeek · " + ToolStrings.Get(language, "provider_login_failed") + " " + message[message.IndexOf('(')..],
        _ => message
    };

    internal static CallbackReply.Page Page(string language, string? error = null) => error is null
        ? new(ToolStrings.Get(language, "provider_login_signed_in"), ToolStrings.Get(language, "provider_login_return"))
        : new(ToolStrings.Get(language, "provider_login_failed"), Error(language, error));
}
