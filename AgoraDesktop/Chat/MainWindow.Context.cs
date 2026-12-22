using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AgoraDesktop;

public partial class MainWindow
{
    private WebCircularProgress _contextRing = null!;
    private WebContextMenu? _contextMenuBody;
    private ContextUsage? _contextUsage;
    private CancellationTokenSource? _contextRequest;
    private long _contextVersion;
    private string? _contextConversation;

    private void InitializeContextPresentation()
    {
        _contextRing = new WebCircularProgress(20, 2.5, ReducedMotion);
        _contextRing.Bind(WebCircularProgress.TrackProperty, this.GetResourceObservable("Selection"));
        _contextRing.UpdateValue(0, true, false);
        ContextButton.Content = _contextRing;
        Closed += (_, _) => { ++_contextVersion; _contextRequest?.Cancel(); _contextRequest?.Dispose(); _contextRequest = null; };
    }

    // Streaming publishes many graph states per second and only the ring moves.
    private const int StreamingContextRefreshIntervalMs = 500;
    private long _contextRefreshAt;

    private async void RefreshContextUsage()
    {
        if (_windowClosed || _contextRing is null) return;
        bool live = _graph?.Runs.Any(run => run.IsLive) == true;
        long now = Environment.TickCount64;
        if (live && now - _contextRefreshAt < StreamingContextRefreshIntervalMs) return;
        _contextRefreshAt = now;
        _contextRequest?.Cancel(); _contextRequest?.Dispose();
        var request = _contextRequest = new CancellationTokenSource();
        long version = ++_contextVersion;
        string conversation = _conversationId;
        var configuration = _configuration;
        // The display graph already carries the in-flight text; price it instead of
        // reading the durable row, which trails by a checkpoint interval.
        var graph = _graph is { } held && held.Conversation.Id == conversation ? held : null;
        if (_contextConversation != conversation)
        {
            _contextConversation = conversation;
            if (_contextMenuBody is not null) _moreMenu?.Close();
            ApplyContextRollout(null);
            ApplyContextUsage(null, false);
        }
        try
        {
            var projection = configuration is null ? (Usage: (ContextUsage?)null, Retained: (System.Collections.Generic.IReadOnlySet<string>?)null) : await Task.Run(async () =>
                (Usage: (ContextUsage?)await _runtime.EstimateContextAsync(conversation, configuration, request.Token, graph),
                 Retained: _runtime.ReadContextOptions().Visualize ? (System.Collections.Generic.IReadOnlySet<string>?)await _runtime.RetainedContextMessageIdsAsync(conversation, configuration, request.Token) : null));
            if (_windowClosed || version != _contextVersion || conversation != _conversationId) return;
            ApplyContextUsage(projection.Usage, true);
            ApplyContextRollout(projection.Retained);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch
        {
            if (version == _contextVersion) { ApplyContextUsage(null, true); ApplyContextRollout(null); }
        }
    }

    private void UpdateChatTitle()
    {
        var conversation = _graph?.Conversation ?? _conversations.FirstOrDefault(value => value.Id == _conversationId);
        var usage = _contextConversation == _conversationId ? _contextUsage : null;
        string title = conversation?.Title?.Trim() ?? "";
        string? subtitle = title.Length > 0 && usage is { EstimatedTokens: > 0 } ? UiText.ContextLabel(usage) : null;
        TitleCapsule.Update(conversation?.Id, title, subtitle, ReducedMotion);
    }

    private void ApplyContextUsage(ContextUsage? usage, bool animate)
    {
        _contextUsage = usage;
        UpdateChatTitle();
        _contextRing.UpdateValue(usage?.Fraction ?? 0, ReducedMotion, animate);
        _contextRing.Bind(WebCircularProgress.ForegroundProperty, this.GetResourceObservable(usage?.OverCompactThreshold == true ? "Error" : "Primary"));
        AutomationProperties.SetName(ContextButton, usage is null ? UiText.Get("Context") : UiText.Detail(UiText.Get("Context"), UiText.ContextLabel(usage)));
        if (usage is not null) _contextMenuBody?.Update(usage, ReducedMotion, animate);
        else if (_contextMenuBody is not null) _moreMenu?.Close();
    }

    private void ShowContext(object? sender, RoutedEventArgs e)
    {
        if (_pageDialog is not null || _moreMenu is not null) return;
        // No priced model yet: still open the menu with a zero-usage projection.
        _contextMenuBody = new WebContextMenu(_contextUsage ?? _runtime.EmptyContextUsage(), ReducedMotion);
        var menu = new WebMoreMenu(ContextButton, [], ReducedMotion, _ =>
        {
            if (_contextMenuBody is null || _moreMenu is not { } current) return;
            Shell.Children.Remove(current); _moreMenu = null; _contextMenuBody = null;
            UpdateOverlayInput();
            ContextButton.Focus();
        }, above: true, content: _contextMenuBody);
        _moreMenu = menu; menu.ZIndex = 30;
        UpdateOverlayInput();
        Grid.SetRow(menu, 1);
        Shell.Children.Add(menu);
        // An informational menu has no menuitems; focus the retained layer for Escape/Tab ownership.
        menu.Focusable = true;
        Dispatcher.UIThread.Post(() => menu.Focus(), DispatcherPriority.Loaded);
    }
}
