using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;

namespace AgoraDesktop.UiTests;

internal static class ContextPresentationTests
{
    private static readonly OpenAiChatConfiguration Model = new(new Uri("https://fixture.invalid/"), "model");
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private static DurableGraphSnapshot Live(string id) => new(new(id, id, "model", 1, 1),
        [new("run", id, null, RunStatus.Active, 1, 1, 1)], [], [], []);

    private static ContextUsage Usage(int messages) => new(4096, 1, 2, messages, 90, true);

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    public static async Task RunAsync()
    {
        await CheckSamplingAsync();
        await CheckLateReadAsync(fail: false);
        await CheckLateReadAsync(fail: true);
        await CheckDisposalAsync();
    }

    private static async Task CheckSamplingAsync()
    {
        var live = Live("a");
        var estimates = new List<DurableGraphSnapshot?>();
        int reads = 0;
        bool visualize = true;
        using var model = new ContextPresentation((_, _, _, graph) =>
        {
            estimates.Add(graph);
            return Task.FromResult(Usage(estimates.Count));
        }, () => new(Visualize: visualize), (_, _, _) =>
        {
            reads++;
            return Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { "row" });
        }, _ => { });
        model.Select("a");
        await model.RefreshAsync(Model, live, 0);
        await model.RefreshAsync(Model, live, 499);
        Check(estimates.Count == 1 && estimates[0] == live && model.Retained?.Contains("row") == true,
            "The matching display snapshot and retained rows survive a skipped live update");
        visualize = false;
        Check(model.Retained == null, "Turning off rollout stops dimming on remount");
        await model.RefreshAsync(Model, live, 500);
        Check(model.Usage == Usage(2) && reads == 1, "At 500 ms the ring updates without a disabled retained read");
        await model.RefreshAsync(Model, Live("other"), 501);
        Check(estimates.Count == 3 && estimates[^1] == null, "An unrelated live graph cannot delay or supply the estimate");
        await model.RefreshAsync(null, live, 502);
        Check(model.Usage == null && model.Retained == null, "Losing configuration clears the estimate");
        await model.RefreshAsync(Model, live, 503);
        Check(model.Usage == Usage(4), "A newly available model can price a live graph immediately");
        await model.RefreshAsync(Model, null, 504);
        Check(model.Usage == Usage(5), "Settlement bypasses the live sampling interval");
    }

    private static async Task CheckLateReadAsync(bool fail)
    {
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource<IReadOnlySet<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var paints = new List<bool>();
        int calls = 0;
        using var model = new ContextPresentation((_, _, _, _) => Task.FromResult(Usage(++calls)),
            () => new(Visualize: true), (_, _, token) =>
            {
                if (calls == 2)
                {
                    entered.SetResult(token);
                    return delayed.Task;
                }
                if (calls == 4) throw new IOException("current failure");
                return Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { calls.ToString() });
            }, paints.Add);
        model.Select("a");
        await model.RefreshAsync(Model, Live("a"), 0);
        var older = model.RefreshAsync(Model, Live("a"), 500);
        var token = await entered.Task.WaitAsync(Limit);
        await model.RefreshAsync(Model, Live("a"), 501);
        Check(!token.IsCancellationRequested && model.Usage == Usage(1), "Skipping a checkpoint preserves the pending read");
        if (!fail)
        {
            model.Select("b");
            Check(!paints[^1] && model.Usage == null && model.Retained == null && token.IsCancellationRequested,
                "Committing a switch revokes the old visit and clears both values without animation");
            model.Select("a");
        }
        await model.RefreshAsync(Model, Live("a"), fail ? 1000 : 502);
        int count = paints.Count;
        if (fail) delayed.SetException(new IOException("stale failure"));
        else delayed.SetResult(new HashSet<string> { "stale" });
        await older.WaitAsync(Limit);
        Check(token.IsCancellationRequested && paints.Count == count && paints[^1] &&
            model.Usage == Usage(3) && model.Retained?.Contains("3") == true,
            fail ? "A failed replaced read cannot clear a newer estimate" : "Returning to A rejects a late result from the first visit");
        await model.RefreshAsync(Model, null, 1001);
        Check(model.Usage == null && model.Retained == null, "A current failure clears usage and dimming together");
    }

    private static async Task CheckDisposalAsync()
    {
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource<ContextUsage>(TaskCreationOptions.RunContinuationsAsynchronously);
        int paints = 0, reads = 0;
        using var model = new ContextPresentation((_, _, token, _) =>
        {
            entered.SetResult(token);
            return delayed.Task;
        }, () => new(Visualize: true), (_, _, _) =>
        {
            reads++;
            return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
        }, _ => paints++);
        model.Select("a");
        var pending = model.RefreshAsync(Model, null, 0);
        var token = await entered.Task.WaitAsync(Limit);
        model.Dispose();
        delayed.SetResult(Usage(1));
        await pending.WaitAsync(Limit);
        model.Select("b");
        await model.RefreshAsync(Model, null, 1);
        Check(token.IsCancellationRequested && reads == 0 && paints == 1 && model.Usage == null,
            "Closing cancels the active estimate and prevents further reads and repaints");
    }
}
