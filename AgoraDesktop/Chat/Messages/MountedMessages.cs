using System;
using System.Collections.Generic;
using System.Linq;
using Agora.Storage;
using Avalonia.Controls;

namespace AgoraDesktop;

// One window's mounted row identities. A page eviction retires media and
// search subscriptions, but preserves conversation-wide expansion history.
internal sealed class MountedMessages
{
    internal readonly Dictionary<string, (StoredMessage Row, MessageEntrance Control)> Rows = new();
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);
    private string? conversation;
    internal readonly Dictionary<(string Row, int Segment), MarkdownView> Bodies = new();
    internal readonly Dictionary<string, StackPanel> ActionHosts = new();
    private readonly Dictionary<string, (bool Continuation, bool TurnTail)> flags = new();
    private bool? ready;
    internal readonly HashSet<string> ExpandedUsers = new(StringComparer.Ordinal);
    internal readonly Dictionary<(string Row, int Group), MessageInfoGroup> Groups = new();
    internal readonly Dictionary<(string Row, int Segment), (MessageInfoItem Item, SegmentAppearance Appearance)> Items = new();
    internal readonly Dictionary<string, (string Label, RetryActivity View)> Retries = new();
    internal readonly Dictionary<(string Row, int Segment), (TimelineSurface Surface, SegmentAppearance Appearance)> Cards = new();

    internal bool FirstAppearance(string id) => seen.Add(id);

    internal bool UpdateReadiness(bool value)
    {
        bool changed = ready != value;
        ready = value;
        return changed;
    }

    internal bool FlagsChanged(string id, (bool Continuation, bool TurnTail) value) =>
        !flags.TryGetValue(id, out var prior) || prior != value;

    internal void RememberFlags(string id, (bool Continuation, bool TurnTail) value) => flags[id] = value;

    internal void SwitchTo(string? id)
    {
        if (conversation != id)
        {
            conversation = id;
            seen.Clear();
            ExpandedUsers.Clear();
        }
    }

    internal void Transfer((StoredMessage Row, MessageEntrance Control) sourceUser, string id)
    {
        if (!Rows.TryGetValue(id, out var transferred) || !ReferenceEquals(transferred.Control, sourceUser.Control))
        {
            Rows.Remove(sourceUser.Row.Id);
            Rows[id] = sourceUser;
            sourceUser.Control.Tag = id;
            seen.Add(id);
        }
    }

    internal (bool Continuation, bool TurnTail) FlagsFor(string id) =>
        flags.TryGetValue(id, out var stored) ? stored : (false, true);

    internal static bool IsModelTurnRow(StoredMessage row) =>
        row.Role == StoredMessageRole.Model && !row.Id.StartsWith("compact_", StringComparison.Ordinal);

    // Use full page indices for both the first batch and recycled controls.
    // A Compact row has model role in storage but separates adjacent turns.
    internal static (bool Continuation, bool TurnTail) TurnFlags(StoredMessage[] rows, int index)
    {
        if (!IsModelTurnRow(rows[index])) return (false, false);
        return (index > 0 && IsModelTurnRow(rows[index - 1]),
            index == rows.Length - 1 || !IsModelTurnRow(rows[index + 1]));
    }

    internal void Retain(StoredMessage[] rows, int[] indices, MessageLayout layout, Action paintSearch)
    {
        var liveIds = indices.Select(i => rows[i].Id).ToHashSet(StringComparer.Ordinal);
        // Never bind a cached Markdown control to a different branch's row.
        foreach (var i in indices)
        {
            var row = rows[i];
            // Editing deliberately transfers the outgoing user's visual to a
            // new ID. Only test reuse when the durable ID itself stayed fixed.
            if (Rows.TryGetValue(row.Id, out var old) && old.Row.Id == row.Id &&
                !MessageLayout.SameOwner(old.Row, row))
                liveIds.Remove(row.Id);
        }
        foreach (var stale in Rows.Keys.Where(id => !liveIds.Contains(id)).ToArray())
        {
            layout.SaveHorizontalPositions(stale, Rows[stale].Control);
            Rows.Remove(stale);
        }
        foreach (var stale in Bodies.Keys.Where(key => !liveIds.Contains(key.Row)).ToArray())
        {
            var view = Bodies[stale];
            view.HtmlImages?.Retire();
            view.Rendered -= paintSearch;
            Bodies.Remove(stale);
        }
        foreach (var stale in ActionHosts.Keys.Where(id => !liveIds.Contains(id)).ToArray()) ActionHosts.Remove(stale);
        foreach (var stale in flags.Keys.Where(id => !liveIds.Contains(id)).ToArray()) flags.Remove(stale);
        foreach (var stale in Retries.Keys.Where(id => !liveIds.Contains(id)).ToArray()) Retries.Remove(stale);
        foreach (var stale in Groups.Keys.Where(key => !liveIds.Contains(key.Row)).ToArray()) Groups.Remove(stale);
        foreach (var stale in Cards.Keys.Where(key => !liveIds.Contains(key.Row)).ToArray()) Cards.Remove(stale);
        foreach (var stale in Items.Keys.Where(key => !liveIds.Contains(key.Row)).ToArray()) Items.Remove(stale);
    }
}
