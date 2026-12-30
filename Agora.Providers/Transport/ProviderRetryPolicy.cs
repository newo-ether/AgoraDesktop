namespace Agora.Providers;

public static class ProviderRetryPolicy
{
    public const int MaximumRetries = 5;
    public static TimeSpan Delay(int retry) => retry switch
    {
        >= 1 and <= 3 => TimeSpan.FromSeconds(5),
        4 or 5 => TimeSpan.FromSeconds(30),
        _ => throw new ArgumentOutOfRangeException(nameof(retry))
    };

    private static readonly string[] Interrupted =
    [
        "the server response could not be read", "unexpected end of stream", "unexpected end of file",
        "unexpected eof", "socket closed", "socket is closed", "connection reset", "connection aborted",
        "connection closed by peer", "broken pipe", "stream was reset", "refused_stream", "timed out", "timeout"
    ];

    private static readonly string[] Permanent =
    [
        "insufficient quota", "quota exhausted", "exhausted quota", "exceeded your current quota",
        "quota has been exhausted", "exceeded your monthly quota", "insufficient balance", "insufficient funds",
        "insufficient credit", "credit balance too low", "credit balance is too low", "credits exhausted",
        "out of credits", "billing hard limit", "billing limit reached", "billing is not active", "billing not active",
        "spending limit reached", "spend limit reached", "usage limit reached", "invalid api key", "incorrect api key",
        "invalid authentication", "authentication failed", "authentication error", "unauthenticated", "unauthorized",
        "forbidden", "permission denied", "permission error", "invalid request", "invalid argument", "bad request",
        "unsupported parameter", "unsupported value", "context length exceeded", "maximum context length",
        "model not found", "content policy violation"
    ];

    internal static bool IsInterrupted(string detail) =>
        Interrupted.Any(part => detail.Contains(part, StringComparison.OrdinalIgnoreCase));

    internal static bool IsPermanent(string detail)
    {
        var normalized = detail.Replace('_', ' ');
        return Permanent.Any(part => normalized.Contains(part, StringComparison.OrdinalIgnoreCase));
    }

    // Preserve the public signature. Only account refresh still depends on output visibility.
    public static bool CanRetry(ProviderFailure failure, bool hasOutput, bool retryRateLimit = true)
    {
        if (failure.Permanent || IsPermanent(failure.Message)) return false;
        if (failure.HttpStatus is { } status)
            return status == 429 ? retryRateLimit : status is 408 or 425 or 500 or 502 or 503 or 504 or 529;
        if (failure.RetryableTransport || IsInterrupted(failure.Message)) return true;
        var message = failure.Message.Replace('_', ' ');
        if (message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("too many requests", StringComparison.OrdinalIgnoreCase)) return retryRateLimit;
        return message.Contains("failed to generate", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("temporarily unavailable", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("overloaded", StringComparison.OrdinalIgnoreCase);
    }
}
