using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Agora.Execution;
using Agora.Storage;

namespace AgoraDesktop;

// messages.js pages whole user rounds, with independent text-cost and ten-round limits.
public sealed class WebMessagePages
{
    public const int TokenWindow = 256 * 1024;
    public const int MaximumRounds = 10;
    public const int MaximumWindows = 3;
    private sealed record Window(string Start, string? End);
    private readonly List<Window> _windows = new();
    private readonly Dictionary<string, (StoredMessage Row, int Cost)> _costs = new(StringComparer.Ordinal);
    private StoredMessage[] _rows = [];
    private int[] _starts = [];
    private string? _conversation;
    public int Start { get; private set; }
    public int End { get; private set; }
    public int RoundCount => _starts.Length;
    public int WindowCount => _windows.Count;
    public bool HasOlder => Start > 0;
    public bool HasNewer => End < RoundCount;
    public string Key => _conversation + ":" + (Start < RoundCount ? _rows[_starts[Start]].Id : "") + ":" +
        (End < RoundCount ? _rows[_starts[End]].Id : "tail");
    public IReadOnlyList<StoredMessage> Rows => End > Start ? _rows[_starts[Start]..RowEnd(End - 1)] : [];

    public void Update(string conversation, StoredMessage[] rows, IReadOnlyDictionary<string, int>? costs = null)
    {
        if (_conversation != conversation) { _conversation = conversation; _windows.Clear(); _costs.Clear(); }
        // Token costs over the whole history are the heaviest part of paging.
        // Callers prepare them off the UI thread alongside the store read.
        if (costs is not null)
            foreach (var row in rows)
            {
                if (_costs.TryGetValue(row.Id, out var cached) && cached.Row == row) continue;
                if (costs.TryGetValue(row.Id, out var value)) _costs[row.Id] = (row, value);
            }
        _rows = rows;
        _starts = rows.Select((row,index)=>(row,index)).Where(value=>value.index==0 || value.row.Role==StoredMessageRole.User).Select(value=>value.index).ToArray();
        var live = rows.Select(row=>row.Id).ToHashSet(StringComparer.Ordinal);
        foreach (string id in _costs.Keys.Where(id=>!live.Contains(id)).ToArray()) _costs.Remove(id);
        _windows.RemoveAll(window=>Resolve(window) is null);
        if (_windows.Count==0 && RoundCount>0) _windows.Add(Fit(0,RoundCount,false));
        ResolveRange();
    }

    public static Dictionary<string, int> EstimateCosts(IEnumerable<StoredMessage> rows)
    {
        var costs = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows) costs[row.Id] = EstimateCost(row);
        return costs;
    }

    public bool Move(int direction)
    {
        if (direction<0 && HasOlder) _windows.Insert(0,Fit(0,Start,false));
        else if (direction>0 && HasNewer) _windows.Add(Fit(End,RoundCount,true));
        else return false;
        if (_windows.Count>MaximumWindows) _windows.RemoveAt(direction<0 ? _windows.Count-1 : 0);
        ResolveRange(); return true;
    }

    public bool Target(string id, bool tail = false)
    {
        int round = RoundOf(id);
        if (round<0 || round>=Start && round<End) return false;
        _windows.Clear(); _windows.Add(tail ? Fit(0,RoundCount,false) : Fit(round,RoundCount,true));
        ResolveRange(); return true;
    }

    public bool Tail()
    {
        if (!HasNewer) return false;
        _windows.Clear(); _windows.Add(Fit(0,RoundCount,false)); ResolveRange(); return true;
    }

    private int RowEnd(int round) => round+1<RoundCount ? _starts[round+1] : _rows.Length;
    private int RoundOf(string id)
    {
        int index=Array.FindIndex(_rows,row=>row.Id==id);
        if (index<0) return -1;
        int round=Array.BinarySearch(_starts,index);
        return round>=0 ? round : ~round-1;
    }
    private (int Start,int End)? Resolve(Window window)
    {
        int start=RoundOf(window.Start), end=window.End is null ? RoundCount : RoundOf(window.End);
        return start>=0 && end>start ? (start,end) : null;
    }
    private void ResolveRange()
    {
        Start=_windows.Count>0 ? Resolve(_windows[0])!.Value.Start : 0;
        End=_windows.Count>0 ? Resolve(_windows[^1])!.Value.End : 0;
    }
    private Window Fit(int start,int end,bool forward)
    {
        if (forward) end=Math.Min(end,start+MaximumRounds); else start=Math.Max(start,end-MaximumRounds);
        int first=forward ? start : end, last=first;
        long tokens=0;
        for (int round=forward ? start : end-1; round>=start && round<end; round+=forward ? 1 : -1)
        {
            if (forward) last=round+1; else first=round;
            for (int index=_starts[round]; index<RowEnd(round); index++) tokens+=Cost(_rows[index]);
            if (tokens>TokenWindow) break;
        }
        return new Window(_rows[_starts[first]].Id,last>=RoundCount ? null : _rows[_starts[last]].Id);
    }
    private int Cost(StoredMessage row)
    {
        if (_costs.TryGetValue(row.Id,out var cached) && cached.Row==row) return cached.Cost;
        int value=EstimateCost(row);
        _costs[row.Id]=(row,value); return value;
    }
    private static int EstimateCost(StoredMessage row)
    {
        var payload=row.Payload.Element;
        long cost=ContextTokenEstimate.CountText(Text(payload,"text"));
        if (payload.TryGetProperty("segments",out var segments) && segments.ValueKind==JsonValueKind.Array)
            foreach (var segment in segments.EnumerateArray())
                switch (Text(segment,"type"))
                {
                    case "thought": case "transcription": cost+=ContextTokenEstimate.CountText(Text(segment,"content")); break;
                    case "tool":
                        cost+=ContextTokenEstimate.CountText(Text(segment,"toolArgs"));
                        cost+=ContextTokenEstimate.CountText(Text(segment,"toolResult")); break;
                }
        return (int)Math.Clamp(cost,1,int.MaxValue);
    }
    private static string Text(JsonElement value,string name) => value.TryGetProperty(name,out var field)
        ? field.ValueKind==JsonValueKind.String ? field.GetString()! : field.GetRawText() : "";
}
