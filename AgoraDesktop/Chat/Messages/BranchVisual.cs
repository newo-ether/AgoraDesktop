using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Automation;

namespace AgoraDesktop;

// UI-thread ownership of the outgoing geometry lasts through the committed
// layout. Leaving the conversation releases only this presentation.
internal sealed class BranchVisual
{
    public required string Conversation { get; init; }
    public required long Epoch { get; init; }
    public required WebMessageEntrance[] Outgoing { get; init; }
    public required Vector Offset { get; init; }
    public string? TargetUser { get; set; }
    public string? TargetRun { get; private set; }
    public (StoredMessage Row, WebMessageEntrance Control)? UserVisual { get; init; }
    public bool Committed { get; private set; }
    private (bool Hit, AccessibilityView View, double Opacity)[] original = [];

    public void Begin()
    {
        original = Outgoing.Select(row =>
            (row.IsHitTestVisible, AutomationProperties.GetAccessibilityView(row), row.BranchOpacity)).ToArray();
        foreach (var row in Outgoing)
        {
            row.IsHitTestVisible = false;
            AutomationProperties.SetAccessibilityView(row, AccessibilityView.Raw);
        }
    }

    public void Commit(BranchReplacement replacement, BranchReplacement.Target target)
    {
        TargetRun = replacement.RunId;
        TargetUser = target.EditedUser ?? TargetUser;
        Committed = true;
    }

    public void Release()
    {
        for (int i = 0; i < original.Length; i++)
        {
            var row = Outgoing[i];
            row.IsHitTestVisible = original[i].Hit;
            AutomationProperties.SetAccessibilityView(row, original[i].View);
            row.SetBranchOpacity(original[i].Opacity);
        }
        original = [];
    }

    public async Task FadeAsync(Visual owner, bool restore, bool reduced, CancellationToken display)
    {
        if (Outgoing.Length == 0) return;
        var initial = Outgoing.Select(row => row.BranchOpacity).ToArray();
        var started = Stopwatch.GetTimestamp();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Paint()
        {
            if (display.IsCancellationRequested) return;
            double progress = reduced ? 1 : Math.Clamp(Stopwatch.GetElapsedTime(started).TotalMilliseconds / 180, 0, 1);
            for (int i = 0; i < Outgoing.Length; i++)
            {
                double target = restore ? original[i].Opacity : 0;
                Outgoing[i].SetBranchOpacity(initial[i] + (target - initial[i]) * progress);
            }
            if (progress >= 1) completion.TrySetResult();
        }
        if (reduced) { Paint(); return; }
        var clock = new FrameTimer(owner, Paint);
        clock.Start();
        try { await completion.Task.WaitAsync(display); }
        finally { clock.Stop(); }
    }
}
