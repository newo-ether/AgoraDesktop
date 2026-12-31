using Agora.Execution.FiloManagement;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class RemoteRefreshTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal async Task CheckRemoteRefreshAsync(RemoteSettingsTests.RecordingManager service)
    {
        var button = Find<Button>("FiloRefresh");
        var viewport = button.GetVisualAncestors().OfType<ScrollViewer>().First();
        var status = Find<Border>("FiloStatus");
        var original = service.Status;
        int reads = service.Reads, commands = service.Commands, detaches = 0, exits = 0;
        button.DetachedFromVisualTree += (_, _) => detaches++;
        button.BringIntoView();
        Check(button.Focus(), "Refresh accepts keyboard focus");
        Point Center() => button.TranslatePoint(new Rect(button.Bounds.Size).Center, window)!.Value;
        if (viewport.Extent.Height > viewport.Viewport.Height + 48)
        {
            var contentY = Center().Y + viewport.Offset.Y;
            viewport.Offset = new Vector(0, 48);
            await UntilAsync(() => Math.Abs(Center().Y - (contentY - 48)) < 1, "Remote scrolled before the click");
        }
        bool Hits(Point location) => window.InputHitTest(location) is Visual at &&
            (at == button || at.GetVisualAncestors().Contains(button));
        await UntilAsync(() => Hits(Center()), "Refresh accepts pointer input");
        var point = Center();
        var offset = viewport.Offset;
        var pointer = new Pointer(91, PointerType.Mouse, true);
        button.RaiseEvent(new PointerEventArgs(InputElement.PointerEnteredEvent, button, pointer, window,
            point, 1, new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other), KeyModifiers.None));
        // Scrolling to the button can move it away from the desktop mouse before our
        // test pointer arrives. Measure exits during this pointer's refresh only.
        button.PointerExited += (_, args) =>
        {
            if (ReferenceEquals(args.Pointer, pointer)) exits++;
        };
        void CheckHover(string label)
        {
            Check(detaches == 0 && exits == 0 && button.IsPointerOver && Hits(point) &&
                ReferenceEquals(button, Lookup<Button>("FiloRefresh")) && viewport.Offset == offset,
                $"Refresh {label} keeps hover and scroll (detaches={detaches}, exits={exits}, over={button.IsPointerOver}, " +
                $"hit={Hits(point)}, scroll={offset.Y}->{viewport.Offset.Y})");
        }
        service.Refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Status = original with { Clients = original.Clients.ToArray() };
        pointer.Capture(button);
        button.RaiseEvent(new PointerPressedEventArgs(button, pointer, window, point, 2,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
        button.RaiseEvent(new PointerReleasedEventArgs(button, pointer, window, point, 3,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
        pointer.Capture(null);
        await UntilAsync(() => Lookup<MaterialCircularProgress>("FiloActionProgress")?.IsEffectivelyVisible == true, "Refresh spinner");
        CheckHover("in progress");
        Click("FiloRefresh");
        Check(service.Reads == reads + 1, "duplicate clicks do not start a second refresh");
        service.Refresh.SetResult();
        service.Refresh = null;
        await UntilAsync(() => Lookup<MaterialCircularProgress>("FiloActionProgress") == null, "Refresh finished");
        await Task.Delay(40);
        CheckHover("on completion");
        Check(ReferenceEquals(status, Find<Border>("FiloStatus")) && button.IsFocused,
            "identical service data retains status and keyboard focus");
        await Snapshot("remote-refresh-hover");
        service.Status = original with { Revision = new string('f', 40), Clients = ["agora-desktop", "codex-cli"] };
        Click("FiloRefresh");
        await UntilAsync(() => Lookup<TextBlock>("FiloStatusDescription")?.Text?.Contains("ffffffff") == true,
            "refresh updates the displayed revision");
        await UntilAsync(() => Lookup<Button>("FiloConfigure")?.GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Text?.Contains('2') == true) == true,
            "refresh updates the connected agent count");
        CheckHover("after a status update");
        service.Status = original with { State = FiloState.Stopped };
        Click("FiloRefresh");
        await UntilAsync(() => Lookup<Button>("FiloStart")?.IsEffectivelyVisible == true, "refresh detects stopped service");
        Check(Lookup<Button>("FiloPair") == null && Lookup<Button>("FiloStop")?.IsEffectivelyVisible != true,
            "stale running actions removed");
        service.FailReads = true;
        Click("FiloRefresh");
        var snackbar = Find<MaterialSnackbar>("SettingsSnackbar");
        await UntilAsync(() => Lookup<Border>("FiloError") != null && snackbar.IsShowing &&
            snackbar.Message.Text == UiText.Get("Could not complete the Filo operation. Refresh and try again."),
            "failed refresh shows the settings snackbar and leaves a retry path");
        service.FailReads = false;
        service.Status = original;
        Click("FiloRefresh");
        await UntilAsync(() => Lookup<Button>("FiloPair")?.IsEffectivelyVisible == true && Lookup<Border>("FiloNotice") == null,
            "fresh service status without an inline notice");
        Check(detaches == 0 && ReferenceEquals(button, Find<Button>("FiloRefresh")) && service.Commands == commands,
            "same Refresh control survives state transitions and recovery without changing the service");
        button.RaiseEvent(new PointerEventArgs(InputElement.PointerExitedEvent, button, pointer, window,
            point, 4, new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other), KeyModifiers.None));
    }
}
