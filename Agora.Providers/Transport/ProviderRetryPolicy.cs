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

    public static bool CanRetry(ProviderFailure failure, bool hasOutput, bool retryRateLimit = true) => !hasOutput &&
        ((retryRateLimit && failure.HttpStatus == 429) || failure.HttpStatus is 502 or 503 or 504 || failure.RetryableTransport ||
         failure.Message.Contains("failed to generate", StringComparison.OrdinalIgnoreCase) ||
         failure.Message.Contains("failed_to_generate", StringComparison.OrdinalIgnoreCase) ||
         failure.Message.Contains("the server response could not be read", StringComparison.OrdinalIgnoreCase) ||
         failure.Message == "The Provider stream ended without a terminal marker.");
}
