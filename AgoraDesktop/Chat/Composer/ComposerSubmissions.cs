using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace AgoraDesktop;

// These are UI leases, not admission decisions. A draft is reserved while
// freezing it and waiting on imports. Entrance ownership lasts through the
// selected run; an overlapping queued send must not retire that run's lease.
internal sealed class ComposerSubmissions
{
    private readonly Dictionary<string, Submission> pending = new(StringComparer.Ordinal);
    private readonly HashSet<Submission> entering = [];
    private readonly HashSet<string> stopping = new(StringComparer.Ordinal);

    public bool IsStopping(string id) => stopping.Contains(id);
    public bool BeginStop(string id) => stopping.Add(id);
    public void EndStop(string id) => stopping.Remove(id);

    public bool IsSubmitting(string conversation) => pending.Values.Any(item => item.Conversation == conversation);
    public bool IsEntering(string conversation) => entering.Any(item => item.Conversation == conversation);
    public Submission? Pending(string owner) => pending.GetValueOrDefault(owner);

    public Submission Begin(string owner, string conversation)
    {
        var submission = new Submission(this, owner, conversation);
        pending.Add(owner, submission);
        return submission;
    }

    public sealed class Submission(ComposerSubmissions tracker, string owner, string conversation) : IDisposable
    {
        public string Conversation { get; } = conversation;
        private readonly CancellationTokenSource cancel = new();
        public CancellationToken Token => cancel.Token;
        public bool Waiting { get; private set; }
        public void Cancel() => cancel.Cancel();

        public void WaitForImports()
        {
            tracker.entering.Add(this);
            Waiting = true;
        }

        public bool Committing()
        {
            if (tracker.Pending(owner) != this || !Waiting) return false;
            Waiting = false;
            return true;
        }

        public void ReleaseDraft()
        {
            if (tracker.Pending(owner) == this) tracker.pending.Remove(owner);
            Waiting = false;
        }

        public void Dispose()
        {
            ReleaseDraft();
            tracker.entering.Remove(this);
            cancel.Dispose();
        }
    }
}
