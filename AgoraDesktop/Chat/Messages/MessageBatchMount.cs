using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;

namespace AgoraDesktop;

// Only the UI thread starts, advances, or retires a batch. Building a row and
// attaching controls can both re-enter selection or begin window shutdown.
internal sealed class MessageBatchMount(StackPanel column, double budgetMs = 8)
{
    private TaskCompletionSource<bool>? pending;
    internal bool Active => pending != null;
    internal Task<bool> Completion { get; private set; } = Task.FromResult(true);

    internal void Cancel()
    {
        var prior = pending;
        pending = null;
        Completion = Task.FromResult(true);
        prior?.TrySetResult(false);
    }

    internal void Start(int count, Func<int, Control> build, Action complete, Action<Exception> failure)
    {
        Cancel();
        var visit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending = visit;
        Completion = visit.Task;
        int next = 0;

        void Advance()
        {
            if (pending != visit) return;
            try
            {
                if (next == 0) column.Children.Clear();
                if (pending != visit) return;
                var budget = Stopwatch.StartNew();
                var chunk = new List<Control>();
                while (next < count)
                {
                    var control = build(next++);
                    if (pending != visit) return;
                    chunk.Add(control);
                    if (budget.Elapsed.TotalMilliseconds >= budgetMs) break;
                }
                column.Children.AddRange(chunk);
                if (pending != visit) return;
                if (next < count)
                {
                    Dispatcher.UIThread.Post(Advance, DispatcherPriority.Background);
                    return;
                }
                complete();
                if (pending != visit) return;
                pending = null;
                visit.TrySetResult(true);
            }
            catch (Exception error)
            {
                if (pending != visit) return;
                pending = null;
                visit.TrySetResult(false);
                failure(error);
            }
        }

        Advance();
    }
}
