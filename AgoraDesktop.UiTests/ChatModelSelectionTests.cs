using Agora.Execution;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class ChatModelSelectionTests
{
    internal static async Task VerifyOverlappingRequests()
    {
        long epoch = 1;
        bool closed = false;
        int updates = 0;
        List<string> notices = [], labels = [];
        TaskCompletionSource<ChatModelState> response = new();
        var selection = new ChatModelSelection(() => Task.CompletedTask, _ => response.Task,
            (_, _) => throw new InvalidOperationException(), () => throw new InvalidOperationException(),
            () => epoch, () => closed, () => false,
            label => { if (label != null) labels.Add(label); },
            () => updates++, () => updates++, () => updates++, notices.Add);

        var older = response;
        var oldLoad = selection.LoadChatModelAsync("same");
        response = new();
        var latest = selection.LoadChatModelAsync("same");
        var chosen = new ChatModelChoice(new("provider", "current"), "Current");
        var state = new ChatModelState([chosen], chosen, null);
        response.SetResult(state);
        Check(await latest && ReferenceEquals(state, selection.State), "latest model request publishes");
        int afterLoad = updates;
        older.SetException(new InvalidOperationException("obsolete"));
        Check(!await oldLoad && ReferenceEquals(state, selection.State) && notices.Count == 0 &&
            updates == afterLoad && labels.SequenceEqual(["Current"]), "obsolete model failure leaves active view untouched");

        response = new();
        var revisit = selection.LoadChatModelAsync("same", menu: true);
        epoch++;
        response.SetResult(new([], null, null));
        Check(!await revisit && ReferenceEquals(state, selection.State) && updates == afterLoad,
            "reopening the same model invalidates the earlier visit");
        response = new();
        var shutdown = selection.LoadChatModelAsync("same", menu: true);
        closed = true;
        response.SetResult(new([], null, null));
        Check(!await shutdown && updates == afterLoad && labels.Count == 1, "late model response after close has no UI effects");
    }
}
