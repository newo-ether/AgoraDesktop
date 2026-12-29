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
    private static readonly JsonSerializerOptions PreviewFormat = new() { WriteIndented = true };
    // Startup reporting and the main window use separate reporter instances.
    private static readonly object PendingGate = new();
    private readonly string directory;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> breadcrumbs = new();
    private DesktopCrashInfo info = new("", "?", 0);
    private int installed;

    public DesktopCrashReporter(string dataRoot) => directory = Path.Combine(dataRoot, "crash");

    public string PendingPath => Path.Combine(directory, "pending.json");

    public IReadOnlyList<string> Breadcrumbs => breadcrumbs.ToArray();

    private static bool KnownEvent(string tag) => tag is "App.start" or "Window.opened";

    // Android CrashReporter.note: a timestamped trail of coarse event tags, bounded at 60.
    public void Note(string message)
    {
        if (!KnownEvent(message)) return;
        breadcrumbs.Enqueue(FormattableString.Invariant($"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} {message}"));
        while (breadcrumbs.Count > MaxBreadcrumbs) breadcrumbs.TryDequeue(out _);
    }

    // Older pending files allowed free text after the timestamp. Apply the allowlist
    // again before preview and upload, including for reports from previous versions.
    private static JsonArray EventTrail(JsonNode? stored)
    {
        var events = new JsonArray();
        if (stored is not JsonArray entries) return events;
        foreach (var entry in entries.TakeLast(MaxBreadcrumbs))
        {
            if (entry is JsonValue value && value.TryGetValue<string>(out var text) &&
                text.IndexOf(' ') == 13 && text.AsSpan(0, 13).IndexOfAnyExceptInRange('0', '9') < 0 &&
                KnownEvent(text[14..]))
                events.Add(text);
        }
        return events;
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
        int depth = 0;
        for (Exception? current = error; current != null && depth++ < 64; current = current.InnerException)
        {
            string heading = (trace.Length > 0 ? Environment.NewLine + "Caused by: " : "") + current.GetType().FullName;
            if (trace.Length + heading.Length > MaxTraceChars) break;
            trace.Append(heading);
            var stack = new StackTrace(current, false);
            for (int i = 0; i < stack.FrameCount && trace.Length < MaxTraceChars; i++)
            {
                var method = stack.GetFrame(i)?.GetMethod();
                if (method?.DeclaringType is not { } type) continue;
                string frame = Environment.NewLine + "   at " + type.FullName + "." + method.Name;
                if (trace.Length + frame.Length > MaxTraceChars) return trace.ToString();
                trace.Append(frame);
            }
        }
        return trace.ToString();
    }

    internal string Write(Exception error) => Write(error, DesktopCrashHardware.Read());

    internal string Write(Exception error, DesktopCrashHardware hardware)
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
        if (hardware.CpuModel is { } model) json["cpuModel"] = model;
        if (hardware.LogicalCores is { } cores) json["logicalCores"] = cores;
        if (hardware.TotalRamBytes is { } bytes) json["totalRamBytes"] = bytes;
        string report = json.ToJsonString();
        Directory.CreateDirectory(directory);
        lock (PendingGate) File.WriteAllText(PendingPath, report);
        return report;
    }

    // Android CrashReporter.pendingReport: null when nothing is waiting or the file is empty.
    public string? PendingReport()
    {
        try
        {
            lock (PendingGate)
            {
                if (!File.Exists(PendingPath) || new DirectoryInfo(directory).LinkTarget != null ||
                    new FileInfo(PendingPath).LinkTarget != null) return null;
                string text = File.ReadAllText(PendingPath);
                if (ReadReport(text) != null) return text;
                // Retire only the exact pre-methods-v1 desktop envelope. Do not touch
                // truncated, third-party, or future reports we cannot identify.
                if (JsonNode.Parse(text) is JsonObject legacy && legacy.Count == 8 &&
                    legacy["packageName"]?.GetValue<string>() == "AgoraDesktop" &&
                    legacy["trace"]?.GetValue<string>() is { Length: > 0 and <= MaxTraceChars } &&
                    legacy["appVersion"]?.GetValue<string>() != null && legacy["versionCode"]?.GetValue<long>() != null &&
                    legacy["os"]?.GetValue<string>() != null && legacy["arch"]?.GetValue<string>() != null &&
                    legacy["ts"]?.GetValue<long>() > 0 && legacy["breadcrumbs"] is JsonArray { Count: <= MaxBreadcrumbs })
                    File.Delete(PendingPath);
                return null;
            }
        }
        catch (Exception) { return null; }
    }

    // Never offer or forward unsanitized traces, even if local cleanup failed.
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
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    public static string TraceOf(string report) => ReadReport(report)?["trace"]?.GetValue<string>() ?? "";

    public void Clear()
    {
        try { lock (PendingGate) File.Delete(PendingPath); }
        catch (Exception) { }
    }

    // A newer report can arrive while the previous one is being previewed or sent.
    public bool ClearIfCurrent(string expected)
    {
        try
        {
            lock (PendingGate)
            {
                if (!File.Exists(PendingPath) || new DirectoryInfo(directory).LinkTarget != null ||
                    new FileInfo(PendingPath).LinkTarget != null || File.ReadAllText(PendingPath) != expected) return false;
                File.Delete(PendingPath);
                return true;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The preview, clipboard and POST body share this projection of the immutable report.
    // Never enrich an older report with hardware details from the current session.
    public static string? SubmissionJson(string reportJson, string packageName)
    {
        if (ReadReport(reportJson) is not { } node) return null;
        try
        {
            var outgoing = new JsonObject { ["packageName"] = packageName };
            foreach (string key in new[] { "trace", "appVersion", "os", "arch", "cpuModel" })
                if (node[key] is JsonValue field && field.TryGetValue<string>(out var text))
                    outgoing[key] = text;
            foreach (string key in new[] { "versionCode", "ts", "logicalCores", "totalRamBytes" })
                if (node[key] is JsonValue field && field.TryGetValue<long>(out var number))
                    outgoing[key] = number;
            outgoing["breadcrumbs"] = EventTrail(node["breadcrumbs"]);
            return outgoing.ToJsonString(PreviewFormat);
        }
        // JsonNode decodes individual strings lazily, so a damaged optional field
        // can still fail here even when the version and trace parsed successfully.
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    public Task<SubmissionResponse> SubmitAsync(HttpClient http, string reportJson, string packageName,
        CancellationToken token = default) =>
        SubmissionJson(reportJson, packageName) is { } payload
            ? SubmissionFeedback.SubmitAsync(http, SubmissionFeedback.CrashEndpoint, payload, token)
            : Task.FromResult(new SubmissionResponse(false));
}
