using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private async Task ConfigureCompactAsync()
    {
        if (_configuration is null) return;
        var id = _conversationId;
        var epoch = _selectionEpoch;
        var options = await CompactDialogAsync(_configuration);
        if (options is not null && CurrentPage(id, epoch)) await RunCompactAsync(id, options);
    }

    private async Task RunCompactAsync(string id, CompactOptions options, string? replace = null)
    {
        var epoch = _selectionEpoch;
        bool Current() => CurrentPage(id, epoch);
        if (!Current()) return;
        try
        {
            var run = await Task.Run(() => _runtime.CompactAsync(id, options.Configuration, options.Retain, options.Prompt,
                options.Preserve, replaceMessageId: replace));
            if (run is null)
            {
                if (!Current()) return;
                var hasHistory = _graph?.Messages.Count > 0;
                Notice(UiText.Get(hasHistory ? "Wait for the current generation to finish" : "Open a conversation first"));
                return;
            }
            if (Current()) await ReloadAsync();
            var result = await run.Completion;
            if (!Current()) return;
            if (!result.Persisted) Notice(UiText.Get("Compact could not be saved. Recovery is required."));
            await ReloadAsync();
        }
        catch (CompactCapacityException error) { if (Current()) Notice(error.Message); }
        catch (Exception error) { if (Current()) Notice(UiText.Detail(UiText.Get("Compact failed"), error.GetType().Name)); }
    }

    private async Task RecompactAsync(StoredMessage row)
    {
        if (_configuration is not { } configuration) return;
        var options = _runtime.ReadContextOptions();
        var model = options.Model ?? configuration.Model;
        bool preserve = options.PreserveSystemPrompt;
        OpenAiChatConfiguration selected;
        try { selected = _runtime.CompactConfiguration(configuration, model, preserve); }
        catch (InvalidOperationException error) { Notice(UiText.Get(error.Message)); return; }
        await RunCompactAsync(row.ConversationId, new CompactOptions(selected, options.RetainCount,
            options.Prompt, preserve), row.Id);
    }

    private async Task DeleteCompactAsync(StoredMessage row)
    {
        var dialog = new WebPageDialog(UiText.Get("Delete compact message?"), ReducedMotion);
        var body = new TextBlock { Text = UiText.Get("Only this compact message will be deleted."), FontSize = 13, LineHeight = 19,
            LetterSpacing = .25, TextWrapping = TextWrapping.Wrap };
        body.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        var failure = new TextBlock { Text = UiText.Get("Failed"), FontSize = 13, LineHeight = 19, LetterSpacing = .25, IsVisible = false };
        failure.Bind(ForegroundProperty, this.GetResourceObservable("Error"));
        dialog.Section.Children.Add(body); dialog.Section.Children.Add(failure);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelDeleteCompact");
        var confirm = MaterialControls.DialogAction("Delete", "ConfirmDelete");
        confirm.Bind(ForegroundProperty, this.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += async (_, _) =>
        {
            if (!dialog.CanDismiss) return;
            dialog.CanDismiss = false; cancel.IsEnabled = confirm.IsEnabled = false;
            failure.IsVisible = false;
            confirm.Content = new WebCircularProgress(20, 3, ReducedMotion);
            try
            {
                // Compose deletes a Compact boundary with beginTreeMutation(scrollToTarget = false):
                // the cover still runs, but the viewport keeps its position and only waits for the
                // layout signature to stabilize.
                await CoverConversationMutationAsync(async () =>
                {
                    await _runtime.DeleteCompactAsync(row.ConversationId, row.Id, expected: row);
                    dialog.CanDismiss = true; dialog.Dismiss();
                    if (_conversationId == row.ConversationId) await ReloadAsync();
                }, CoverLayoutSample);
            }
            catch
            {
                dialog.CanDismiss = true; cancel.IsEnabled = confirm.IsEnabled = true;
                failure.IsVisible = true;
                confirm.Content = new TextBlock { Text = UiText.Get("Retry"), FontSize = 13, LineHeight = 18,
                    FontWeight = FontWeight.Medium, LetterSpacing = .1 };
                Avalonia.Automation.AutomationProperties.SetName(confirm, UiText.Get("Retry"));
            }
        };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm); dialog.Section.Children.Add(dialog.Footer);
        await OpenPageDialogAsync(dialog, cancel);
    }

    private static bool CompactRunning(StoredMessage row) =>
        row.Status is not (StoredMessageStatus.Success or StoredMessageStatus.Stopped or StoredMessageStatus.Error);

    private Control CompactRow(StoredMessage row) => new CompactPillView(this, row);

    // A compact checkpoint that only extends the summary keeps the mounted pill, so its
    // spinner, hover and width transition survive. The web CompactPill animates only on
    // presentation or label changing, never on the same running state.
    private static bool UpdateCompactTail(WebMessageEntrance entrance, StoredMessage previous, StoredMessage row)
    {
        if (!row.Id.StartsWith("compact_", StringComparison.Ordinal) ||
            entrance.Child is not CompactPillView pill) return false;
        pill.Update(row);
        return true;
    }

    private sealed class CompactPillView : MaterialButton
    {
        // ContextCompactPill in MessageItem.kt: Surface shape 100 dp, 240 ms FastOutSlowIn
        // color/size/crossfade transitions. The mark crossfades between the 18 dp spinner and
        // the rounded state icon; AnimatedContent fades the label while its SizeTransform
        // animates the pill width. Reduced motion snaps both.
        private const double MotionMilliseconds = 240;
        private const string CompressGeometry = "M4 10c0 .55.45 1 1 1h14c.55 0 1-.45 1-1s-.45-1-1-1H5c-.55 0-1 .45-1 1m10.79-6H13V2c0-.55-.45-1-1-1s-1 .45-1 1v2H9.21a.5.5 0 0 0-.36.85l2.79 2.79c.2.2.51.2.71 0l2.79-2.79c.32-.31.1-.85-.35-.85M9.21 19H11v2c0 .55.45 1 1 1s1-.45 1-1v-2h1.79c.45 0 .67-.54.35-.85l-2.79-2.79c-.2-.2-.51-.2-.71 0l-2.79 2.79a.5.5 0 0 0 .36.85M5 14h14c.55 0 1-.45 1-1s-.45-1-1-1H5c-.55 0-1 .45-1 1s.45 1 1 1";
        private const string StopCircleGeometry = "F0 M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10s10-4.48 10-10S17.52 2 12 2m3 14H9c-.55 0-1-.45-1-1V9c0-.55.45-1 1-1h6c.55 0 1 .45 1 1v6c0 .55-.45 1-1 1";
        private const string ErrorGeometry = "M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10s10-4.48 10-10S17.52 2 12 2m0 11c-.55 0-1-.45-1-1V8c0-.55.45-1 1-1s1 .45 1 1v4c0 .55-.45 1-1 1m1 4h-2v-2h2z";

        private readonly MainWindow _owner;
        private readonly Grid _markSlot;
        private readonly Grid _labelSlot;
        private TextBlock _label;
        private TextBlock? _labelOutgoing;
        private Control? _mark;
        private Control? _markOutgoing;
        private readonly SplineEasing _ease = MotionClock.Standard;
        private readonly FrameTimer _motion;
        private long _started;
        private double _fromWidth, _toWidth;
        private string _presentation = "";
        private string _labelText = "";
        private Size _lastSize;
        private StoredMessage _row;

        public CompactPillView(MainWindow owner, StoredMessage row)
        {
            _owner = owner;
            _row = row;
            Name = "CompactPill";
            CornerRadius = new CornerRadius(100);
            Padding = new Thickness(7, 0);
            MinHeight = 42;
            Margin = new Thickness(0, 8);
            HorizontalAlignment = HorizontalAlignment.Center;
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("32,7,*,7,32"), MinHeight = 42 };
            _markSlot = new Grid { Width = 32, Height = 32, VerticalAlignment = VerticalAlignment.Center };
            header.Children.Add(new CrossfadeSurface(_markSlot));
            _labelSlot = new Grid { VerticalAlignment = VerticalAlignment.Center };
            _label = MakeLabel();
            _labelSlot.Children.Add(_label);
            var labels = new CrossfadeSurface(_labelSlot);
            Grid.SetColumn(labels, 2); header.Children.Add(labels);
            Content = header;
            var actions = MessageButton("CompactActions", UiText.Get("Compact actions"), MoreGeometry);
            actions.Classes.Add("compactAction");
            Grid.SetColumn(actions, 4); header.Children.Add(actions);
            // The trailing IconButton rides the Surface content colour, never primary.
            actions.Bind(ForegroundProperty, this.GetObservable(ForegroundProperty));
            actions.Click += (_, e) =>
            {
                e.Handled = true;
                var displayed = _row;
                bool running = CompactRunning(displayed);
                bool idle = !running && _owner._graph?.Runs.Any(run => run.IsLive) == false;
                _owner.OpenMessageMenu(actions,
                [
                    new("RecompactMenu", UiText.Get("Recompact"), RefreshGeometry, async () => await _owner.RecompactAsync(_row), idle && _owner._configuration is not null),
                    new("DeleteCompactMenu", UiText.Get("Delete"), DeleteGeometry, async () => await _owner.DeleteCompactAsync(displayed), idle, true)
                ]);
            };
            Click += (_, _) => _owner.ShowCompactDetails(_row);
            SizeChanged += (_, e) => _lastSize = e.NewSize;
            _motion = new FrameTimer(this, TickMotion);
            Update(row);
            if (!owner.ReducedMotion)
                Transitions = new Transitions
                {
                    // animateColor(tween(240)) from ContextCompactPill.
                    new BrushTransition { Property = BackgroundProperty, Duration = TimeSpan.FromMilliseconds(MotionMilliseconds), Easing = _ease },
                    new BrushTransition { Property = ForegroundProperty, Duration = TimeSpan.FromMilliseconds(MotionMilliseconds), Easing = _ease }
                };
            DetachedFromVisualTree += (_, _) => FinishMotion();
        }

        private static TextBlock MakeLabel() => new()
        {
            FontSize = 13, LineHeight = 18, LetterSpacing = .1, FontWeight = FontWeight.Medium,
            TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left
        };

        public void Update(StoredMessage row)
        {
            _row = row;
            bool running = CompactRunning(row);
            string presentation = running ? "running" : row.Status switch
            {
                StoredMessageStatus.Success => "success",
                StoredMessageStatus.Stopped => "stopped",
                _ => "error"
            };
            string text = UiText.Get(running ? "Compacting context\u2026" : row.Status switch
            {
                StoredMessageStatus.Success => "Context Compact",
                StoredMessageStatus.Stopped => "Compact stopped",
                _ => "Compact error"
            });
            bool initialized = _presentation.Length != 0;
            bool presentationChanged = initialized && _presentation != presentation;
            if (initialized && !presentationChanged)
            {
                _labelText = text;
                if (_label.Text != text) _label.Text = text;
                return;
            }
            _presentation = presentation;
            _labelText = text;
            bool error = row.Status == StoredMessageStatus.Error;
            ApplyColors(error);
            Control newMark = BuildMark(presentation, error);
            if (!presentationChanged || _owner.ReducedMotion || TopLevel.GetTopLevel(this) is null)
            {
                FinishMotion();
                _label.Text = text;
                _label.Opacity = 1;
                _labelSlot.Children.Clear();
                _labelSlot.Children.Add(_label);
                _mark = newMark;
                newMark.Opacity = 1;
                _markSlot.Children.Clear();
                _markSlot.Children.Add(newMark);
                Width = double.NaN;
                return;
            }
            double from = _lastSize.Width > 0 ? _lastSize.Width : double.IsNaN(Width) || Width <= 0 ? Bounds.Width : Width;
            FinishMotion();
            var outgoingLabel = _label;
            var incomingLabel = MakeLabel();
            incomingLabel.Text = text;
            outgoingLabel.Opacity = 1;
            incomingLabel.Opacity = 0;
            _labelSlot.Children.Clear();
            _labelSlot.Children.Add(outgoingLabel);
            _labelSlot.Children.Add(incomingLabel);
            _label = incomingLabel;
            _labelOutgoing = outgoingLabel;
            double target = NaturalWidth(incomingLabel);
            if (from <= 0) from = target;
            var outgoingMark = _mark;
            if (outgoingMark is not null) outgoingMark.Opacity = 1;
            newMark.Opacity = 0;
            _markSlot.Children.Clear();
            if (outgoingMark is not null) _markSlot.Children.Add(outgoingMark);
            _markSlot.Children.Add(newMark);
            _mark = newMark;
            _markOutgoing = outgoingMark;
            _fromWidth = from;
            _toWidth = target;
            _started = Stopwatch.GetTimestamp();
            Width = from;
            _motion.Start();
        }

        private void ApplyColors(bool error)
        {
            Classes.Set("compactError", error);
            Bind(BackgroundProperty, _owner.GetResourceObservable(error ? "CompactErrorFill" : "Selection"));
            Bind(ForegroundProperty, _owner.GetResourceObservable(error ? "CompactErrorInk" : "OnSelection"));
        }

        private Control BuildMark(string presentation, bool error)
        {
            Control mark;
            if (presentation == "running")
            {
                var spinner = new WebCircularProgress(18, 2, _owner.ReducedMotion)
                {
                    Width = 18, Height = 18,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
                spinner.Bind(WebCircularProgress.ForegroundProperty, spinner.GetResourceObservable(error ? "Muted" : "OnSelection"));
                mark = spinner;
            }
            else
            {
                string geometry = presentation switch
                {
                    "error" => ErrorGeometry,
                    "stopped" => StopCircleGeometry,
                    _ => CompressGeometry
                };
                var icon = new WebIcon
                {
                    Width = 18, Height = 18, Viewport = 24, Data = StreamGeometry.Parse(geometry),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
                icon.Bind(WebIcon.ForegroundProperty, icon.GetResourceObservable(error ? "Muted" : "OnSelection"));
                mark = icon;
            }
            mark.Opacity = 1;
            return mark;
        }

        private double NaturalWidth(TextBlock label)
        {
            label.Measure(Size.Infinity);
            // 7 dp leading, the 32 dp mark, 7 dp, the label, then the 7 dp gap plus the
            // 32 dp MoreVert IconButton, mirroring the phone's Row.
            return Math.Ceiling(label.DesiredSize.Width + 32 + 7 + 7 + 32 + Padding.Left + Padding.Right +
                BorderThickness.Left + BorderThickness.Right);
        }

        private void TickMotion()
        {
            double elapsed = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
            double progress = Math.Clamp(elapsed / MotionMilliseconds, 0, 1);
            double eased = _ease.Ease(progress);
            Width = _fromWidth + (_toWidth - _fromWidth) * eased;
            if (_labelOutgoing is not null) _labelOutgoing.Opacity = 1 - eased;
            _label.Opacity = eased;
            if (_markOutgoing is not null) _markOutgoing.Opacity = 1 - eased;
            if (_mark is not null) _mark.Opacity = eased;
            if (progress >= 1) FinishMotion();
        }

        private void FinishMotion()
        {
            _motion.Stop();
            Width = double.NaN;
            _labelSlot.Children.Clear();
            _label.Opacity = 1;
            _labelSlot.Children.Add(_label);
            _labelOutgoing = null;
            _markSlot.Children.Clear();
            if (_mark is not null)
            {
                _mark.Opacity = 1;
                _markSlot.Children.Add(_mark);
            }
            _markOutgoing = null;
        }
    }

    private sealed class CompactDetails : StackPanel
    {
        public string MessageId { get; }
        private bool _waiting;
        private readonly MarkdownView _markdown = new(true);
        private readonly TextBlock _pending = new()
        {
            Name = "CompactPending", Text = UiText.Get("Context compacting…"), IsHitTestVisible = false,
            FontSize = 13, LineHeight = 20.9, Margin = new Thickness(0, 8, 0, 0), Opacity = 0
        };
        private readonly TextBlock _error = new()
        {
            Name = "CompactDetailError", TextWrapping = TextWrapping.Wrap, Opacity = .55,
            FontSize = 16, LineHeight = 24, Margin = new Thickness(0, 8, 0, 4)
        };

        public CompactDetails(StoredMessage row, bool reducedMotion)
        {
            MessageId = row.Id;
            _pending.Bind(ForegroundProperty, this.GetResourceObservable("Primary"));
            _error.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
            if (!reducedMotion)
                _pending.Transitions = new Transitions { new DoubleTransition
                    { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(180) } };
            Children.Add(new Grid { Children = { _markdown, _pending } });
            Children.Add(_error);
            _pending.Loaded += (_, _) => _pending.Opacity = _waiting ? 1 : 0;
            Update(row);
        }

        public void Update(StoredMessage row)
        {
            var payload = row.Payload.Element;
            string text = StringValue(payload, "text");
            bool running = CompactRunning(row);
            bool waiting = running && string.IsNullOrWhiteSpace(text);
            _waiting = waiting;
            if (_pending.IsLoaded) _pending.Opacity = waiting ? 1 : 0;
            _markdown.Update(text, running);
            _error.Text = StringValue(payload, "statusDetail", StringValue(payload, "error", UiText.Get("Generation failed")));
            _error.IsVisible = row.Status == StoredMessageStatus.Error && !string.IsNullOrWhiteSpace(_error.Text);
        }
    }

    private void ShowCompactDetails(StoredMessage row)
    {
        DetailLayer.Open(UiText.Get("Context Compact"));
        DetailContent.Children.Add(new CompactDetails(row, ReducedMotion));
    }

    private void RefreshCompactDetails(StoredMessage[] path)
    {
        if (!DetailLayer.IsOpen || DetailContent.Children.FirstOrDefault() is not CompactDetails details)
            return;
        if (path.FirstOrDefault(row => row.Id == details.MessageId) is { } current) details.Update(current);
        else DetailLayer.HideDetails();
    }
}
