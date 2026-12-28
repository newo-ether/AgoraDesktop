using System;
using System.Collections.Generic;
using System.Linq;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

public partial class MainWindow
{
    private readonly Dictionary<string, string> _interactionPages = new();
    private readonly HashSet<string> _foldedInteractions = new();
    private readonly Dictionary<long, bool> _shellTrust = new();
    private WebInteractionPages? _interactionPageBody;
    private string? _interactionBodyOwner;
    private bool _interactionPageChanged;
    private WebInteractionAppearance? _interactionAppearance;

    private void ShellInteractionChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_windowClosed || _closingRuntime) return;
        _notifications?.RefreshPrompts();
        UpdateDrawerViewport();
        RenderShellInteraction();
    });

    private void RenderShellInteraction()
    {
        var all = _runtime.Questions.Requests;
        foreach (var stale in _questionDrafts.Keys.Where(id => all.All(set => set.Id != id)).ToArray())
            _questionDrafts.Remove(stale);
        var pending = _runtime.ShellConfirmation.Pending;
        foreach (long stale in _shellTrust.Keys.Where(id => pending?.Id != id).ToArray()) _shellTrust.Remove(stale);
        var pages = new List<(string Key, ShellConfirmation? Shell, UserQuestionSet? Set, int Question)>();
        if (pending?.ConversationId == _conversationId) pages.Add(("shell:" + pending.Id, pending, null, 0));
        foreach (var set in all.Where(set => set.ConversationId == _conversationId))
            for (int index = 0; index < set.Questions.Count; index++) pages.Add(($"question:{set.Id}:{index}", null, set, index));
        if (pages.Count == 0)
        {
            _interactionAppearance?.Hide(() =>
            {
                InteractionHost.Children.Remove(_interactionAppearance!);
                _interactionAppearance = null;
                InteractionHost.IsVisible = InteractionHost.Children.Count > 0;
                if (!InteractionHost.IsVisible) InteractionHost.ResetLift();
            });
            if (_interactionAppearance is null && InteractionHost.Children.Count == 0) InteractionHost.IsVisible = false;
            _interactionPages.Remove(_conversationId);
            _foldedInteractions.Remove(_conversationId);
            _interactionPageBody = null;
            _interactionBodyOwner = null;
            _interactionPageChanged = false;
            return;
        }
        InteractionHost.IsVisible = true;
        if (_interactionAppearance is null)
        {
            _interactionAppearance = new WebInteractionAppearance(ReducedMotion);
            InteractionHost.Children.Add(_interactionAppearance);
        }
        string? selected = _interactionPages.GetValueOrDefault(_conversationId);
        int page = Math.Max(0, pages.FindIndex(item => item.Key == selected));
        var current = pages[page];
        _interactionPages[_conversationId] = current.Key;
        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, 6, 0, 0) };
        var navigation = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        Grid.SetColumn(navigation, 2); actions.Children.Add(navigation);
        void Move(int delta)
        {
            _interactionPageChanged = true;
            _interactionPages[_conversationId] = pages[page + delta].Key;
            RenderShellInteraction();
        }
        if (page > 0)
        {
            var back = InteractionAction(UiText.Get("Back"), "InteractionBack");
            back.Click += (_, e) => { e.Handled = true; Move(-1); };
            navigation.Children.Add(back);
        }
        if (page + 1 < pages.Count)
        {
            var next = InteractionAction(UiText.Get("Next"), "InteractionNext", current.Shell is null);
            next.Click += (_, e) => { e.Handled = true; Move(1); };
            navigation.Children.Add(next);
        }
        Control body;
        bool busy = current.Set?.Delivering == true;
        if (current.Shell is { } shell)
        {
            var stack = new StackPanel { Spacing = 10 };
            var command = Body(shell.Summary);
            command.FontFamily = AgoraFontCollection.Code; command.FontSize = 13; command.LineHeight = 20;
            command.TextWrapping = TextWrapping.NoWrap;
            command.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("OnSurface"));
            var code = new Border
            {
                CornerRadius = new CornerRadius(24), ClipToBounds = true,
                Child = new ScrollViewer { MaxHeight = 200, Padding = new Thickness(12), Content = command,
                    HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto }
            };
            code.Bind(Border.BackgroundProperty, this.GetResourceObservable("SurfaceContainerLow"));
            stack.Children.Add(code);
            var trust = new MaterialCheckBox(reduced: ReducedMotion) { Name = "TrustShellServer", HorizontalAlignment = HorizontalAlignment.Stretch, Content = new TextBlock {
                Text = UiText.Get("Always allow this server"), TextWrapping = TextWrapping.Wrap },
                IsChecked = _shellTrust.GetValueOrDefault(shell.Id) };
            trust.IsCheckedChanged += (_, _) => _shellTrust[shell.Id] = trust.IsChecked == true;
            stack.Children.Add(trust);
            body = stack;
            var deny = InteractionAction(UiText.Get("Deny"), "DenyShell");
            deny.Classes.Add("denyAction");
            var allow = InteractionAction(UiText.Get("Allow once"), "AllowShell", true);
            void Resolve(bool accepted)
            {
                if (!_runtime.ShellConfirmation.Resolve(shell.Id, accepted, trust.IsChecked == true)) return;
                actions.IsEnabled = false; stack.IsEnabled = false;
            }
            deny.Click += (_, e) => { e.Handled = true; Resolve(false); };
            allow.Click += (_, e) => { e.Handled = true; Resolve(true); };
            navigation.Children.Add(deny); navigation.Children.Add(allow);
        }
        else
        {
            body = QuestionBody(current.Set!, current.Question, actions, navigation, page == pages.Count - 1);
        }
        if (_interactionBodyOwner != _conversationId)
        {
            _interactionBodyOwner = _conversationId;
            _interactionPageBody = new WebInteractionPages();
        }
        var surface = _interactionPageBody!.Parent as CrossfadeSurface ?? new CrossfadeSurface(_interactionPageBody);
        if (surface.Parent is Panel previous) previous.Children.Remove(surface);
        _interactionPageBody.Show(body, _interactionPageChanged && !_foldedInteractions.Contains(_conversationId), ReducedMotion);
        _interactionPageChanged = false;
        _interactionAppearance.Show(InteractionCard(UiText.Get(current.Shell is null ? "Ask User" : "Approval"),
            current.Shell is null ? HelpGeometry : TerminalGeometry, current.Shell?.Server,
            pages.Count > 1 ? $"{page + 1} / {pages.Count}" : "", surface, actions, busy));
    }

}
