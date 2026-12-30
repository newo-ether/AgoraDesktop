using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Layout;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class StreamingCardTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    // Keep the press down across several real presenter updates, including a second,
    // simultaneously changing tool. A cache hit after a detach is still a failure.
    internal async Task StreamingCardsAsync(DesktopRuntime runtime)
    {
        var shell = Find<Grid>("Shell");
        var panel = new StackPanel { ZIndex = 6, MaxWidth = 410, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10, 80) };
        shell.Children.Add(panel);
        try
        {
            foreach (string mode in new[] { "grouped_timeline", "timeline", "bottom_sheet" })
            {
                runtime.Settings.Update(settings =>
                {
                    settings["toolCallDisplayMode"] = mode == "timeline" ? mode : "grouped_timeline";
                    settings["thinkingSegmentDisplayMode"] = mode == "bottom_sheet" ? mode : "inline";
                });
                string[] kinds = ["transcription", "thought", "tool", "hosted_tool", "tool"];
                int revision = 0;
                StoredMessage Snapshot(int index)
                {
                    var segments = kinds.Take(index + 1).Select((type, i) => new
                    {
                        type, content = $"segment {i} version {revision}", streamKey = $"s{i}",
                        toolCallId = $"tool{i}", toolName = "web_search", toolState = "calling",
                        toolArgs = JsonSerializer.Serialize(new { query = $"query {i} version {revision}" })
                    });
                    return new StoredMessage("row-" + mode, "fixture", null, "run", 1, StoredMessageRole.Model,
                        index < 2 ? StoredMessageStatus.Thinking : StoredMessageStatus.ToolCalling, 1,
                        payload: new JsonObjectPayload(JsonSerializer.Serialize(new { segments })));
                }
                for (int index = 0; index < kinds.Length; index++)
                {
                    string label = $"{mode}/{kinds[index]} #{index}";
                    void Advance()
                    {
                        revision++;
                        var row = Snapshot(index);
                        window.PresentAssistantRow(panel, row, true);
                        window.RefreshSegmentDetails([row]);
                        window.UpdateLayout();
                    }
                    Advance();
                    await Task.Delay(470);
                    var items = panel.GetVisualDescendants().OfType<MessageInfoItem>().ToArray();
                    Check(items.Length == index + 1, label + " all segments present");
                    Button target = mode == "bottom_sheet"
                        ? panel.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ThinkingGroup")
                        : items[index];
                    await PressDuringStreamAsync(target, Advance, label);
                    await UntilAsync(() => Find<Control>("DetailLayer").IsVisible, label + " sheet opened");
                    if (mode == "bottom_sheet")
                    {
                        await Task.Delay(520);
                        var entry = Details.Children.OfType<MessageInfoItem>().ElementAt(index);
                        Find<ScrollViewer>("DetailScroll").Offset = new Vector(0, 9999);
                        await Task.Delay(100);
                        await PressDuringStreamAsync(entry, Advance, label + " list");
                    }
                    Advance();
                    if (index < 2)
                        Check(Details.Children.OfType<MarkdownView>().Single().Source == $"segment {index} version {revision}",
                            label + " latest detail text");
                    else Check(Details.Children.Single().Name == "ToolDetailPanel", label + " tool detail");
                    await CloseDetailsAsync();
                }
            }
        }
        finally
        {
            shell.Children.Remove(panel);
            runtime.Settings.Update(settings =>
            {
                settings["toolCallDisplayMode"] = "grouped_timeline";
                settings["thinkingSegmentDisplayMode"] = "bottom_sheet";
            });
        }
    }

    private async Task PressDuringStreamAsync(Button target, Action advance, string label)
    {
        Point Center() => target.TranslatePoint(new Rect(target.Bounds.Size).Center, window)!.Value;
        Point point = Center();
        bool Hit() => window.InputHitTest(point) is Visual visual &&
            (visual == target || visual.GetVisualAncestors().Contains(target));
        // The compositor can still be presenting the previous layout after a sheet
        // transition. Only the initial pointer placement may follow the target.
        await UntilAsync(() =>
        {
            point = Center();
            return Hit();
        }, label + " ready for pointer");
        Check(Hit(), label + " initial hit");
        int detached = 0, exits = 0, clicks = 0;
        target.DetachedFromVisualTree += (_, _) => detached++;
        target.PointerExited += (_, _) => exits++;
        target.AddHandler(Button.ClickEvent, (_, _) => clicks++, handledEventsToo: true);
        var pointer = new Pointer(92, PointerType.Mouse, true);
        target.RaiseEvent(new PointerEventArgs(InputElement.PointerEnteredEvent, target, pointer, window,
            point, 1, new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other), KeyModifiers.None));
        for (int i = 0; i < 5; i++)
        {
            if (i == 2)
            {
                // Routed events bypass the mouse device's implicit capture on press.
                pointer.Capture(target);
                target.RaiseEvent(new PointerPressedEventArgs(target, pointer, window, point, 5,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
            }
            advance();
            await Task.Delay(24);
            Check(detached == 0 && exits == 0 && Hit() && target.IsPointerOver,
                $"{label} hover retained (detach={detached}, exit={exits}, hit={Hit()}, over={target.IsPointerOver}, point={point}, bounds={target.Bounds})");
            if (i >= 2) Check(target.IsPressed && pointer.Captured == target,
                $"{label} press retained (pressed={target.IsPressed}, capture={pointer.Captured == target})");
        }
        target.RaiseEvent(new PointerReleasedEventArgs(target, pointer, window, point, 160,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
        pointer.Capture(null);
        Check(clicks == 1, label + " exactly one click");
    }
}
