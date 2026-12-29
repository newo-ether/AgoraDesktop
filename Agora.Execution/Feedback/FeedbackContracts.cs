namespace Agora.Execution;

public interface IRatingService
{
    Task<SubmissionResponse> SubmitRatingAsync(int rating, string app, string appVersion, long versionCode,
        string? name = null, string? email = null, string? comment = null, CancellationToken token = default);
    bool ClaimSubmissionMessage(string id);
}

public interface IDesktopFeedback : IRatingService
{
    bool DesktopAutoUpdate { get; }
    Task<DesktopUpdateInfo?> CheckDesktopUpdateAsync(string currentVersion, CancellationToken token = default);
    Task<DesktopUpdateInfo?> CheckDesktopUpdateIfDueAsync(string currentVersion, CancellationToken token = default);
    bool CheckRatingPrompt(long now);
    void MarkRatingPromptDismissed();
    void MarkRatingPromptSubmitted();
    Task<SubmissionResponse> SubmitCrashReportAsync(DesktopCrashReporter reporter, string reportJson,
        string packageName, CancellationToken token = default);
}

public sealed partial class DesktopRuntime : IDesktopFeedback { }
