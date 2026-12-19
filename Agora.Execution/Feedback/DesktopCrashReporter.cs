using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed record DesktopCrashInfo(string PackageName, string AppVersion, long VersionCode);

// Android util/CrashReporter.kt: an opt-in crash report is written once to disk on an uncaught
// exception and the process then dies as usual. The next launch offers to send it; nothing leaves
// the machine without that explicit action. The report holds a stack trace, coarse environment
// data, a bounded breadcrumb trail with timestamps, and nothing about the user's content.
public sealed class DesktopCrashReporter
{
    public const int MaxTraceChars = 60_000;
    public const int MaxBreadcrumbs = 60;
    private readonly string directory;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> breadcrumbs = new();
    private DesktopCrashInfo info = new("", "?", 0);
    private int installed;

    public DesktopCrashReporter(string dataRoot) => directory = Path.Combine(dataRoot, "crash");

    public string PendingPath => Path.Combine(directory, "pending.json");

    public IReadOnlyList<string> Breadcrumbs => breadcrumbs.ToArray();

    // Android CrashReporter.note: a timestamped trail of coarse event tags, bounded at 60.
    public void Note(string message)
    {
        breadcrumbs.Enqueue($"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} {message}");
        while (breadcrumbs.Count > MaxBreadcrumbs) breadcrumbs.TryDequeue(out _);
    }

    // Android CrashReporter.install: call once as early as possible so startup crashes are caught too.
    public void Install(DesktopCrashInfo app)
    {
        info = app;
        if (Interlocked.Exchange(ref installed, 1) != 0) return;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception error) TryWrite(error);
        };
    }

    public void TryWrite(Exception error)
    {
        try { Write(error); }
        catch (Exception) { }
    }

    internal string Write(Exception error)
    {
        string trace = error.ToString();
        if (trace.Length > MaxTraceChars) trace = trace[..MaxTraceChars];
        var json = new JsonObject
        {
            ["packageName"] = info.PackageName,
            ["trace"] = trace,
            ["appVersion"] = info.AppVersion,
            ["versionCode"] = info.VersionCode,
            ["os"] = RuntimeInformation.OSDescription,
            ["arch"] = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
            ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["breadcrumbs"] = new JsonArray(breadcrumbs.Select(item => (JsonNode?)JsonValue.Create(item)).ToArray())
        };
        string report = json.ToJsonString();
        Directory.CreateDirectory(directory);
        File.WriteAllText(PendingPath, report);
        return report;
    }

    // Android CrashReporter.pendingReport: null when nothing is waiting or the file is empty.
    public string? PendingReport()
    {
        try
        {
            if (!File.Exists(PendingPath)) return null;
            string text = File.ReadAllText(PendingPath);
            return text.Length == 0 ? null : text;
        }
        catch (Exception) { return null; }
    }

    public static string TraceOf(string report)
    {
        try
        {
            using var document = JsonDocument.Parse(report);
            return document.RootElement.TryGetProperty("trace", out var trace) && trace.ValueKind == JsonValueKind.String
                ? trace.GetString() ?? "" : "";
        }
        catch (JsonException) { return ""; }
    }

    public void Clear()
    {
        try { File.Delete(PendingPath); }
        catch (Exception) { }
    }

    // Android CrashReporter.submit: the stored report plus the current package name, POSTed as JSON.
    public Task<SubmissionResponse> SubmitAsync(HttpClient http, string reportJson, string packageName,
        CancellationToken token = default)
    {
        string payload;
        try
        {
            var node = JsonNode.Parse(reportJson)!.AsObject();
            node["packageName"] = packageName;
            payload = node.ToJsonString();
        }
        catch (Exception) { return Task.FromResult(new SubmissionResponse(false)); }
        return SubmissionFeedback.SubmitAsync(http, SubmissionFeedback.CrashEndpoint, payload, token);
    }
}
