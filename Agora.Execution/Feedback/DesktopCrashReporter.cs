using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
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
    private const string TraceFormat = "methods-v1";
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

    // Messages, custom exception formatters and source locations can contain file names,
    // request data or credentials. Only collect type and method names from the runtime.
    private static string AnonymousTrace(Exception error)
    {
        var trace = new StringBuilder();
        for (Exception? current = error; current != null && trace.Length < MaxTraceChars; current = current.InnerException)
        {
            if (trace.Length > 0) trace.AppendLine().Append("Caused by: ");
            trace.Append(current.GetType().FullName);
            var stack = new StackTrace(current, false);
            for (int i = 0; i < stack.FrameCount && trace.Length < MaxTraceChars; i++)
            {
                var method = stack.GetFrame(i)?.GetMethod();
                if (method?.DeclaringType is not { } type) continue;
                trace.AppendLine().Append("   at ").Append(type.FullName).Append('.').Append(method.Name);
            }
        }
        return trace.ToString(0, Math.Min(trace.Length, MaxTraceChars));
    }

    internal string Write(Exception error)
    {
        var json = new JsonObject
        {
            ["packageName"] = info.PackageName,
            ["traceFormat"] = TraceFormat,
            ["trace"] = AnonymousTrace(error),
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
            return TraceOf(text).Length == 0 ? null : text;
        }
        catch (Exception) { return null; }
    }

    // Leave legacy reports on disk, but never offer or forward unsanitized traces.
    private static JsonObject? ReadReport(string report)
    {
        try
        {
            if (JsonNode.Parse(report) is not JsonObject node ||
                node["traceFormat"] is not JsonValue format || !format.TryGetValue<string>(out var version) ||
                version != TraceFormat || node["trace"] is not JsonValue value ||
                !value.TryGetValue<string>(out var text) || text.Length is 0 or > MaxTraceChars) return null;
            return node;
        }
        catch (Exception error) when (error is JsonException or ArgumentException) { return null; }
    }

    public static string TraceOf(string report) => ReadReport(report)?["trace"]?.GetValue<string>() ?? "";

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
            if (ReadReport(reportJson) is not { } node) return Task.FromResult(new SubmissionResponse(false));
            var outgoing = new JsonObject { ["packageName"] = packageName };
            foreach (string key in new[] { "trace", "appVersion", "versionCode", "os", "arch", "ts", "breadcrumbs" })
                outgoing[key] = node[key]?.DeepClone();
            payload = outgoing.ToJsonString();
        }
        catch (Exception) { return Task.FromResult(new SubmissionResponse(false)); }
        return SubmissionFeedback.SubmitAsync(http, SubmissionFeedback.CrashEndpoint, payload, token);
    }
}
