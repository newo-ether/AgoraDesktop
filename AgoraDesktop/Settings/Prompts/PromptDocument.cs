using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgoraDesktop;

// Same escaping rules as Compose PromptDocument. Both views project a single source document.
internal sealed class PromptDocument
{
    private static readonly Regex Tokens = new(@"\\(?:\\|\{\{)|\{\{([a-zA-Z0-9_]+)\}\}", RegexOptions.CultureInvariant);
    private readonly HashSet<string> known;
    private readonly JsonArray original;
    private readonly string initial;
    private readonly int role;
    public string Text { get; private set; }
    public int Start, End;
    public bool Changed => Text != initial;
    public bool Valid => role == 0 || Markers().Count(m => m.Groups[1].Value == "prompt") == 1;
    public IEnumerable<string> Available => Variables.Where(key => role != 0 || key is not ("sent_time" or "sent_date" or "message_model_id"))
        .Concat(role != 0 && !Markers().Any(m => m.Groups[1].Value == "prompt") ? ["prompt"] : Array.Empty<string>());
    private static readonly string[] Variables = ["time","date","sent_time","sent_date","active_memory","memory_catalog","skill_catalog","current_model_id","message_model_id"];

    public PromptDocument(JsonArray items, int role)
    {
        original = items;
        this.role = role;
        initial = Text = string.Concat(items.OfType<JsonObject>().Select(item => item["type"]!.GetValue<string>() == "PREDEFINED"
            ? "{{" + item["value"]!.GetValue<string>() + "}}" : Escape(item["value"]!.GetValue<string>())));
        known = Variables.Where(key => role != 0 || key is not ("sent_time" or "sent_date" or "message_model_id")).ToHashSet();
        if (role != 0) known.Add("prompt");
        foreach (var item in items.OfType<JsonObject>().Where(i => i["type"]!.GetValue<string>() == "PREDEFINED"))
            known.Add(item["value"]!.GetValue<string>());
    }

    public string Label(string key) => key switch
    {
        "time" => UiText.Get("Current Time"), "date" => UiText.Get("Current Date"), "sent_time" => UiText.Get("Send Time"), "sent_date" => UiText.Get("Send Date"),
        "active_memory" => UiText.Get("Active Memory"), "memory_catalog" => UiText.Get("Memory Catalog"), "skill_catalog" => UiText.Get("Skill Catalog"),
        "current_model_id" => UiText.Get("Current Model ID"), "message_model_id" => UiText.Get("Message Model ID"), "model_id" => UiText.Get("Current Model ID (Legacy)"),
        "prompt" => role == 1 ? UiText.Get("User Message") : role == 2 ? UiText.Get("Assistant Reply") : UiText.Get("Prompt"), _ => key
    };
    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("{{", "\\{{");
    private IEnumerable<Match> Markers() => Tokens.Matches(Text).Where(m => known.Contains(m.Groups[1].Value));
    public readonly record struct Span(int Offset, int Length, int Source, int Count, bool Chip);
    public List<Span> Spans { get; } = new();
    public string Display { get; private set; } = "";

    public string Project(bool plain)
    {
        Spans.Clear();
        if (plain) return Display = Text;
        return Display = Tokens.Replace(Text, Replace);
        string Replace(Match m)
        {
            string key = m.Groups[1].Value;
            bool chip = known.Contains(key);
            if (!chip && !m.Value.StartsWith('\\')) return m.Value;
            string value = chip ? "\u00a0" + Label(key).Replace(' ', '\u00a0') + "\u00a0" : m.Value[1..];
            int shift = Spans.Count == 0 ? 0 : Spans[^1].Offset + Spans[^1].Length - Spans[^1].Source - Spans[^1].Count;
            Spans.Add(new(m.Index + shift, value.Length, m.Index, m.Length, chip));
            return value;
        }
    }

    public int Map(int index, bool toSource, bool? right = null)
    {
        int shift = 0;
        foreach (var span in Spans)
        {
            var (a,n,b,k) = toSource ? (span.Offset,span.Length,span.Source,span.Count) : (span.Source,span.Count,span.Offset,span.Length);
            if (index <= a) break;
            if (index < a+n) return (right ?? (index-a >= n/2.0)) ? b+k : b;
            shift = b+k-a-n;
        }
        return index + shift;
    }

    public void Replace(int start, int end, string value)
    {
        Text = Text[..start] + value + Text[end..];
        Start = End = start + value.Length;
    }

    public void Edit(string display, bool plain)
    {
        if (plain) { Text = display; return; }
        int left = 0, right = 0;
        int count = Math.Min(Display.Length, display.Length);
        while (left < count && Display[left] == display[left]) left++;
        while (right < count-left && Display[^(right+1)] == display[^(right+1)]) right++;
        bool insert = left + right == Display.Length;
        int a = Map(left, true, insert ? null : false);
        int b = insert ? a : Map(Display.Length-right, true, true);
        Replace(a, b, display[left..(display.Length-right)]);
    }

    public JsonArray Items()
    {
        if (!Changed) return original;
        var result = new JsonArray();
        void Add(string type, string value) => result.Add(new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["type"] = type, ["value"] = value });
        int at = 0;
        foreach (var m in Markers())
        {
            Literal(Text[at..m.Index]);
            Add("PREDEFINED", m.Groups[1].Value);
            at = m.Index + m.Length;
        }
        Literal(Text[at..]);
        return result;
        void Literal(string s)
        {
            if (s.Length != 0) Add("CUSTOM", Tokens.Replace(s, m => m.Value.StartsWith('\\') ? m.Value[1..] : m.Value));
        }
    }
}
