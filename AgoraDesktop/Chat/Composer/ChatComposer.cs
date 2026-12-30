using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Threading;

namespace AgoraDesktop;

// A mounted editor is shorter lived than both the window and an admitted send.
// The text field, attachment tiles and media prompts belong to that exact mount.
internal sealed class ChatComposer : Border, IDisposable
{
    private DesktopRuntime runtime = null!;
    private Func<bool> reducedMotion = null!;
    private TextBox input = null!;
    private ScrollViewer scroll = null!;
    private StackPanel strip = null!;
    private Button attach = null!, model = null!, send = null!;
    private Grid slot = null!;
    private Control sendGlyph = null!, stopGlyph = null!, voiceGlyph = null!, endGlyph = null!;
    private readonly Dictionary<string, ComposerAttachmentTile> tiles = new(StringComparer.Ordinal);
    private bool restoring, disposed;
    private volatile ComposerSession? mounted;
    internal ComposerSession Session => mounted!;
    internal bool Empty => string.IsNullOrWhiteSpace(input.Text) && Session.Draft.Attachments.Count == 0;
    internal event Action? Changed;
    internal event Action<string>? Notice;
    internal event Action? SelectionRequested;
    internal event Action<DraftAttachment>? PreviewRequested;

    internal void Initialize(Window host, DesktopRuntime runtime, Func<bool> reducedMotion)
    {
        this.runtime = runtime;
        this.reducedMotion = reducedMotion;
        input = host.FindControl<TextBox>("DraftInput")!;
        scroll = host.FindControl<ScrollViewer>("ComposerAttachmentScroll")!;
        strip = host.FindControl<StackPanel>("ComposerAttachmentStrip")!;
        attach = host.FindControl<Button>("AttachButton")!;
        model = host.FindControl<Button>("ModelButton")!;
        send = host.FindControl<Button>("SendButton")!;
        slot = host.FindControl<Grid>("SendSlot")!;
        sendGlyph = host.FindControl<Control>("SendGlyph")!;
        stopGlyph = host.FindControl<Control>("StopGlyph")!;
        voiceGlyph = host.FindControl<Control>("VoiceGlyph")!;
        endGlyph = host.FindControl<Control>("CallEndGlyph")!;
        HorizontalEdgeFade.Attach(scroll);
        input.TextChanging += InputChanged;
        runtime.ConfigureImagePreparer(runtime.PrepareDraftImageAsync);
        runtime.ComposerDraftChanged += OnDraftChanged;
        runtime.DraftWriter.Failed += OnSaveFailure;
    }

    private void InputChanged(object? sender, TextChangingEventArgs e)
    {
        if (restoring || disposed || mounted is not { } session) return;
        session.Edit(input.Text ?? "");
        Changed?.Invoke();
    }

    internal void Mount(string owner)
    {
        if (disposed) return;
        mounted?.Detach();
        var next = new ComposerSession(runtime, owner);
        mounted = next;
        strip.Children.Clear();
        tiles.Clear();
        try { next.Open(); }
        catch (Exception error) { Notice?.Invoke(UiText.Detail(UiText.Get("Storage unavailable"), error.GetType().Name)); }
        restoring = true;
        try
        {
            if (input.Text != next.Draft.Text) input.Text = next.Draft.Text;
        }
        finally { restoring = false; }
        Changed?.Invoke();
        RenderAttachments();
        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed && next == mounted && next.Current) SelectionRequested?.Invoke();
        }, DispatcherPriority.Background);
    }

    // Notifications can be published on a worker. Capture the reference there,
    // then check the same mount again before reading and after resuming on UI.
    private void OnDraftChanged(string owner)
    {
        var session = mounted;
        if (session?.Owner != owner) return;
        Dispatcher.UIThread.Post(async () =>
        {
            if (disposed || session != mounted) return;
            try
            {
                if (!await session.RefreshAsync() || disposed || session != mounted) return;
                RenderAttachments();
                Changed?.Invoke();
                SelectionRequested?.Invoke();
            }
            catch (Exception error)
            {
                if (!disposed && session == mounted)
                    Notice?.Invoke(UiText.Detail(UiText.Get("Storage unavailable"), error.GetType().Name));
            }
        });
    }

    private void OnSaveFailure(string owner, Exception error)
    {
        var session = mounted;
        if (session?.Owner != owner) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed && session == mounted)
                Notice?.Invoke(UiText.Detail(UiText.Get("Draft save failed"), error.GetType().Name));
        });
    }

    private ComposerAttachmentTile CreateTile(ComposerSession session, string id)
    {
        ComposerAttachmentTile? tile = null;
        DraftAttachment? Current() => !disposed && session == mounted && session.Current &&
            tiles.TryGetValue(id, out var visible) && visible == tile ? visible.Item : null;
        tile = new ComposerAttachmentTile(id, System.IO.Path.Combine(runtime.Paths.Root, "media"), reducedMotion(),
            () => { if (Current() is { } item) PreviewRequested?.Invoke(item); },
            () => { if (attach.IsEnabled && Current() is { } item) session.Retry(item); },
            () => { if (attach.IsEnabled && Current() is { } item) session.Remove(item); });
        return tile;
    }

    private void RenderAttachments()
    {
        var session = Session;
        var items = session.Draft.Attachments;
        scroll.IsVisible = items.Count > 0;
        var retained = items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        foreach (string id in tiles.Keys.Where(id => !retained.Contains(id)).ToArray())
        {
            strip.Children.Remove(tiles[id]);
            tiles.Remove(id);
        }
        for (int position = 0; position < items.Count; position++)
        {
            var item = items[position];
            if (!tiles.TryGetValue(item.Id, out var tile))
            {
                tile = CreateTile(session, item.Id);
                tiles.Add(item.Id, tile);
            }
            tile.Update(item, attach.IsEnabled);
            int current = strip.Children.IndexOf(tile);
            if (current == position) continue;
            if (current >= 0) strip.Children.Move(current, position);
            else strip.Children.Insert(position, tile);
        }
    }

    internal readonly record struct Actions(bool Busy, bool Waiting, bool Stop, bool Enabled, bool VoiceReady);

    internal Actions UpdateAvailability(bool ready, bool busy, bool transitioning, bool waiting,
        bool live, bool queued, bool configured)
    {
        bool stop = Empty && live;
        bool submitting = busy || transitioning;
        bool editable = ready && Session.Current;
        bool valid = editable && Session.Draft.Attachments.All(item => item.State is "processing" or "ready");
        bool enabled = ready && (waiting || !submitting && (stop || valid && configured && (!Empty || queued)));
        model.IsEnabled = editable && !submitting;
        // A send freezes its own revision. Allow typing the next one during admission.
        input.IsReadOnly = !editable;
        bool canAttach = editable && !busy;
        if (attach.IsEnabled != canAttach)
        {
            attach.IsEnabled = canAttach;
            if (!disposed) RenderAttachments();
        }
        return new(submitting, waiting, stop, enabled, editable && !submitting && !waiting);
    }

    private SendButtonState? previousSend;
    private bool? validModel;
    private MaterialCircularProgress? busyGlyph;
    private long busyRevision;
    private IDisposable? modelInk, sendInk, sendFill, busyInk;
    internal string SendAction => previousSend?.Action ?? "Send";

    internal void PresentSend(SendButtonState state, bool configured, bool closing)
    {
        send.IsEnabled = !closing && state.Actionable;
        if (disposed) return;
        if (validModel != configured)
        {
            validModel = configured;
            modelInk?.Dispose();
            modelInk = model.Bind(Button.ForegroundProperty, this.GetResourceObservable(configured ? "Primary" : "InvalidModelInk"));
        }
        if (previousSend == state) return;
        var previous = previousSend;
        previousSend = state;
        Avalonia.Automation.AutomationProperties.SetName(send, UiText.Get(state.Action));
        sendFill?.Dispose();
        sendInk?.Dispose();
        sendFill = send.Bind(Button.BackgroundProperty, this.GetResourceObservable(state.Actionable ? "Primary" : "SurfaceVariant"));
        sendInk = send.Bind(Button.ForegroundProperty, this.GetResourceObservable(state.Actionable ? "OnPrimary" : "Muted"));
        FadeSendGlyph(sendGlyph, state.Glyph == ComposerGlyph.Send);
        FadeSendGlyph(stopGlyph, state.Glyph == ComposerGlyph.Stop);
        FadeSendGlyph(voiceGlyph, state.Glyph == ComposerGlyph.Voice);
        FadeSendGlyph(endGlyph, state.Glyph == ComposerGlyph.CallEnd);
        if (state.Glyph == ComposerGlyph.Busy)
        {
            busyRevision++;
            if (busyGlyph is null)
            {
                busyGlyph = new MaterialCircularProgress(24, 3, reducedMotion()) { Opacity = 0 };
                slot.Children.Add(busyGlyph);
            }
            busyInk?.Dispose();
            busyInk = busyGlyph.Bind(MaterialCircularProgress.ForegroundProperty,
                this.GetResourceObservable(state.Actionable ? "OnPrimary" : "Muted"));
            FadeSendGlyph(busyGlyph, true);
        }
        else if (busyGlyph is { } outgoing && previous?.Glyph == ComposerGlyph.Busy)
        {
            FadeSendGlyph(outgoing, false);
            _ = RetireProgressAsync(outgoing, busyRevision);
        }
    }

    private static void FadeSendGlyph(Control glyph, bool visible)
    {
        glyph.Transitions ??= new Transitions
        {
            new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(200), Easing = new LinearEasing() }
        };
        glyph.Opacity = visible ? 1 : 0;
    }

    private async Task RetireProgressAsync(MaterialCircularProgress glyph, long revision)
    {
        await Task.Delay(220);
        if (disposed || busyGlyph != glyph || revision != busyRevision || previousSend?.Glyph == ComposerGlyph.Busy) return;
        slot.Children.Remove(glyph);
        busyGlyph = null;
        busyInk?.Dispose();
        busyInk = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        mounted?.Detach();
        runtime.ComposerDraftChanged -= OnDraftChanged;
        runtime.DraftWriter.Failed -= OnSaveFailure;
        input.TextChanging -= InputChanged;
        modelInk?.Dispose();
        sendInk?.Dispose();
        sendFill?.Dispose();
        busyInk?.Dispose();
    }
}
