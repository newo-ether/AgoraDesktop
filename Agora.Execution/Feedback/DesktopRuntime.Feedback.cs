namespace Agora.Execution;

// Compatibility entry points for IDesktopFeedback and the existing application callers.
public sealed partial class DesktopRuntime
{
    public const int RatingPromptMessages = RatingService.RatingPromptMessages;
    public const int RatingPromptDays = RatingService.RatingPromptDays;
    private RatingService Feedback => new(Settings, http);
    private ReleaseChecker? releaseChecker;
    private ReleaseChecker Releases => LazyInitializer.EnsureInitialized(ref releaseChecker, () => new ReleaseChecker(Settings, http));

    public bool DesktopAutoUpdate => Releases.DesktopAutoUpdate;
    internal static int CompareVersions(string a, string b) => ReleaseChecker.CompareVersions(a, b);
    public Task<DesktopUpdateInfo?> CheckDesktopUpdateAsync(string currentVersion, CancellationToken token = default) =>
        Releases.CheckDesktopUpdateAsync(currentVersion, token);
    public Task<DesktopUpdateInfo?> CheckDesktopUpdateIfDueAsync(string currentVersion, CancellationToken token = default) =>
        Releases.CheckDesktopUpdateIfDueAsync(currentVersion, token);

    public bool CheckRatingPrompt(long now) => Feedback.CheckRatingPrompt(now);
    public void MarkRatingPromptSubmitted() => Feedback.MarkRatingPromptSubmitted();
    public void MarkRatingPromptDismissed() => Feedback.MarkRatingPromptDismissed();
    public void IncrementMessagesSent() => Feedback.IncrementMessagesSent();
    public int TotalMessagesSent() => Feedback.TotalMessagesSent();
    public bool ClaimSubmissionMessage(string id) => Feedback.ClaimSubmissionMessage(id);

    public Task<SubmissionResponse> SubmitRatingAsync(int rating, string app, string appVersion, long versionCode,
        string? name = null, string? email = null, string? comment = null, CancellationToken token = default) =>
        Feedback.SubmitRatingAsync(rating, app, appVersion, versionCode, name, email, comment, token);

    public Task<SubmissionResponse> SubmitCrashReportAsync(DesktopCrashReporter reporter, string reportJson,
        string packageName, CancellationToken token = default) =>
        Feedback.SubmitCrashReportAsync(reporter, reportJson, packageName, token);
}
