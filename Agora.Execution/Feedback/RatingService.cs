using Agora.Storage;
using System.Text.Json.Nodes;

namespace Agora.Execution;

// Android MainApplicationDialogs rating prompt, SettingsManager counters and claimSubmissionMessage.
internal sealed class RatingService(DesktopSettingsStore settings, HttpClient http) : IRatingService
{
    public const int RatingPromptMessages = 3;
    public const int RatingPromptDays = 7;
    private const long DayMilliseconds = 86_400_000;

    private bool ReadFlag(string name) =>
        settings.Read().Element.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.True;

    // Android MainApplicationDialogs: the first launch records the baseline and never prompts in
    // that same session; later launches prompt when the user sent enough messages and enough time
    // has passed, unless the prompt was already submitted or dismissed.
    public bool CheckRatingPrompt(long now)
    {
        var root = settings.Read().Element;
        long firstLaunch = 0;
        bool recorded = root.TryGetProperty("firstLaunchTime", out var first) && first.TryGetInt64(out firstLaunch);
        if (!recorded)
        {
            settings.Update(value => value["firstLaunchTime"] = now);
            return false;
        }
        if (ReadFlag("ratingPromptSubmitted") || ReadFlag("ratingPromptDismissed")) return false;
        int messages = root.TryGetProperty("totalMessagesSent", out var sent) && sent.TryGetInt32(out int count) ? count : 0;
        if (messages < RatingPromptMessages) return false;
        return (now - firstLaunch) / DayMilliseconds >= RatingPromptDays;
    }

    public void MarkRatingPromptSubmitted() => settings.Update(root => root["ratingPromptSubmitted"] = true);

    public void MarkRatingPromptDismissed() => settings.Update(root => root["ratingPromptDismissed"] = true);

    public void IncrementMessagesSent() => settings.Update(root =>
    {
        int count = root["totalMessagesSent"] is JsonValue value && value.TryGetValue<int>(out int current) ? current : 0;
        root["totalMessagesSent"] = count + 1;
    });

    public int TotalMessagesSent()
    {
        var root = settings.Read().Element;
        return root.TryGetProperty("totalMessagesSent", out var sent) && sent.TryGetInt32(out int count) ? count : 0;
    }

    // Android data/SubmissionMessageReceipts.claimSubmissionMessage: each follow-up message is
    // shown at most once per installation.
    public bool ClaimSubmissionMessage(string id)
    {
        bool claimed = false;
        settings.Update(root =>
        {
            if (root["displayedSubmissionMessages"] is JsonArray shown)
            {
                foreach (var item in shown)
                    if (item is JsonValue value && value.TryGetValue<string>(out var seen) && seen == id) return;
                shown.Add(id);
            }
            else root["displayedSubmissionMessages"] = new JsonArray(id);
            claimed = true;
        });
        return claimed;
    }

    // Android ui/settings/RatingForm.kt: optional fields are omitted when blank; everything else
    // is transmitted exactly as typed.
    public Task<SubmissionResponse> SubmitRatingAsync(int rating, string app, string appVersion, long versionCode,
        string? name = null, string? email = null, string? comment = null, CancellationToken token = default)
    {
        var json = new JsonObject
        {
            ["rating"] = rating,
            ["app"] = app,
            ["appVersion"] = appVersion,
            ["versionCode"] = versionCode
        };
        if (!string.IsNullOrWhiteSpace(name)) json["name"] = name;
        if (!string.IsNullOrWhiteSpace(email)) json["email"] = email;
        if (!string.IsNullOrWhiteSpace(comment)) json["comment"] = comment;
        return SubmissionFeedback.SubmitAsync(http, SubmissionFeedback.RatingEndpoint, json.ToJsonString(), token);
    }

    // Android MainApplicationDialogs crash submit: the stored report is POSTed with the
    // current package name; the caller clears the pending report only on an accepted answer.
    public Task<SubmissionResponse> SubmitCrashReportAsync(DesktopCrashReporter reporter, string reportJson,
        string packageName, CancellationToken token = default) =>
        reporter.SubmitAsync(http, reportJson, packageName, token);
}
