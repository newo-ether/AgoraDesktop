using System.Diagnostics;
using Agora.Storage;
using Avalonia.Animation;
using static AgoraDesktop.SettingsIcons;
using Avalonia.Controls.Primitives;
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

internal sealed class ConversationPrompts(
    ComposerToolsRow InteractionHost, AskUserController questions, ShellConfirmationController confirmation,
    Func<string> current, Func<bool> closing, Func<bool> reduced, Action promptsChanged, Action<string> Notice)
{
    private string _conversationId => current();
    private bool ReducedMotion => reduced();
    private readonly Dictionary<string, string> _interactionPages = new();
    private readonly HashSet<string> _foldedInteractions = new();
    private readonly Dictionary<long, bool> _shellTrust = new();
    private InteractionPages? _interactionPageBody;
    private string? _interactionBodyOwner;
    private bool _interactionPageChanged;
    private InteractionAppearance? _interactionAppearance;

    internal void Attach()
    {
        confirmation.Changed += Changed;
        questions.Changed += Changed;
    }

    internal void Detach()
    {
        confirmation.Changed -= Changed;
        questions.Changed -= Changed;
    }

    internal string? Indicator(string id) => confirmation.Pending?.ConversationId == id ? UiText.Get("Approval") :
        questions.Requests.Any(q => q.ConversationId == id) ? UiText.Get("Ask User") : null;

    private void Changed() => Dispatcher.UIThread.Post(() =>
    {
        if (closing()) return;
        promptsChanged();
        Render();
    });

    internal void Render()
    {
        var all = questions.Requests;
        foreach (var stale in _questionDrafts.Keys.Where(id => all.All(set => set.Id != id)).ToArray())
            _questionDrafts.Remove(stale);
        var pending = confirmation.Pending;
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
            _interactionAppearance = new InteractionAppearance(ReducedMotion);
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
            Render();
        }
        if (page > 0)
        {
            var back = InteractionCard.Action(UiText.Get("Back"), "InteractionBack");
            back.Click += (_, e) => { e.Handled = true; Move(-1); };
            navigation.Children.Add(back);
        }
        if (page + 1 < pages.Count)
        {
            var next = InteractionCard.Action(UiText.Get("Next"), "InteractionNext", current.Shell is null);
            next.Click += (_, e) => { e.Handled = true; Move(1); };
            navigation.Children.Add(next);
        }
        Control body;
        bool busy = current.Set?.Delivering == true;
        if (current.Shell is { } shell)
        {
            var stack = new StackPanel { Spacing = 10 };
            var command = new SearchableTextBlock { Text = shell.Summary, Classes = { "body" } };
            command.FontFamily = AgoraFontCollection.Code; command.FontSize = 13; command.LineHeight = 20;
            command.TextWrapping = TextWrapping.NoWrap;
            command.Bind(TextBlock.ForegroundProperty, InteractionHost.GetResourceObservable("OnSurface"));
            var code = new Border
            {
                CornerRadius = new CornerRadius(24), ClipToBounds = true,
                Child = new ScrollViewer { MaxHeight = 200, Padding = new Thickness(12), Content = command,
                    HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto }
            };
            code.Bind(Border.BackgroundProperty, InteractionHost.GetResourceObservable("SurfaceContainerLow"));
            stack.Children.Add(code);
            var trust = new MaterialCheckBox(reduced: ReducedMotion) { Name = "TrustShellServer", HorizontalAlignment = HorizontalAlignment.Stretch, Content = new TextBlock {
                Text = UiText.Get("Always allow this server"), TextWrapping = TextWrapping.Wrap },
                IsChecked = _shellTrust.GetValueOrDefault(shell.Id) };
            trust.IsCheckedChanged += (_, _) => _shellTrust[shell.Id] = trust.IsChecked == true;
            stack.Children.Add(trust);
            body = stack;
            var deny = InteractionCard.Action(UiText.Get("Deny"), "DenyShell");
            deny.Classes.Add("denyAction");
            var allow = InteractionCard.Action(UiText.Get("Allow once"), "AllowShell", true);
            void Resolve(bool accepted)
            {
                if (!confirmation.Resolve(shell.Id, accepted, trust.IsChecked == true)) return;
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
            _interactionPageBody = new InteractionPages();
        }
        var surface = _interactionPageBody!.Parent as CrossfadeSurface ?? new CrossfadeSurface(_interactionPageBody);
        if (surface.Parent is Panel previous) previous.Children.Remove(surface);
        _interactionPageBody.Show(body, _interactionPageChanged && !_foldedInteractions.Contains(_conversationId), ReducedMotion);
        _interactionPageChanged = false;
        _interactionAppearance.Show(InteractionCard.Create(new(UiText.Get(current.Shell is null ? "Ask User" : "Approval"),
            current.Shell is null ? InteractionCard.HelpGeometry : InteractionCard.TerminalGeometry, current.Shell?.Server,
            pages.Count > 1 ? $"{page + 1} / {pages.Count}" : ""), surface, actions, busy,
            _foldedInteractions.Contains(_conversationId), ReducedMotion, folded =>
            {
                if (folded) _foldedInteractions.Add(_conversationId);
                else
                {
                    _foldedInteractions.Remove(_conversationId);
                    InteractionHost.RevealEditor();
                }
            }));
    }


    private sealed class QuestionDraft(int count)
    {
        public UserAnswer[] Answers = Enumerable.Range(0, count).Select(_ => new UserAnswer([], null, false)).ToArray();
        public bool[] Own = new bool[count];
    }
    private readonly Dictionary<string, QuestionDraft> _questionDrafts = new();

    private Control QuestionBody(UserQuestionSet request, int page, Grid actions, StackPanel navigation, bool last)
    {
        if (!_questionDrafts.TryGetValue(request.Id, out var draft))
            _questionDrafts.Add(request.Id, draft = new QuestionDraft(request.Questions.Count));
        var question = request.Questions[page];
        if (question.Options.Count == 0) draft.Own[page] = true;
        var answer = draft.Answers[page];
        var selected = answer.Choices.ToHashSet(StringComparer.Ordinal);
        var panel = new StackPanel { Spacing = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        panel.Children.Add(new TextBlock { Text = question.Question, FontSize = 14, LineHeight = 20,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        var text = new MaterialTextField { Name = "QuestionAnswer", Text = answer.Text ?? "", PlaceholderText = UiText.Get("Your answer..."),
            Classes = { "interactionAnswer" }, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            IsVisible = draft.Own[page], MaxHeight = 114, Margin = new Thickness(0, 10, 0, 0) };
        var optionControls = new List<ToggleButton>();
        var send = InteractionCard.Action(UiText.Get("Send"), "SendAnswers", true);
        send.IsVisible = last;
        send.IsEnabled = draft.Answers.Any(a => a.Answered);
        bool updating = false;
        void SaveDraft()
        {
            string? own = draft.Own[page] ? text.Text?.Trim() : null;
            draft.Answers[page] = new UserAnswer(question.Options.Where(selected.Contains).ToArray(), own,
                selected.Count > 0 || !string.IsNullOrWhiteSpace(own));
            send.IsEnabled = draft.Answers.Any(a => a.Answered);
        }
        ToggleButton Choice(string label, bool chosen)
        {
            ToggleButton control = question.AllowMultiple ? new MaterialCheckBox() : new MaterialRadioButton();
            control.HorizontalAlignment = HorizontalAlignment.Stretch;
            control.Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 20 };
            control.IsChecked = chosen;
            panel.Children.Add(control);
            return control;
        }
        foreach (string option in question.Options)
        {
            var control = Choice(option, selected.Contains(option));
            control.IsCheckedChanged += (_, _) =>
            {
                if (updating) return;
                updating = true;
                if (control.IsChecked == true)
                {
                    if (!question.AllowMultiple)
                    {
                        selected.Clear();
                        foreach (var other in optionControls.Where(c => c != control)) other.IsChecked = false;
                        draft.Own[page] = false; text.IsVisible = false;
                    }
                    selected.Add(option);
                }
                else selected.Remove(option);
                updating = false; SaveDraft();
            };
            optionControls.Add(control);
        }
        if (question.Options.Count != 0)
        {
            var own = Choice(UiText.Get("Answer in your own words"), draft.Own[page]);
            own.Name = "CustomAnswerChoice";
            own.IsCheckedChanged += (_, _) =>
            {
                if (updating) return;
                updating = true;
                draft.Own[page] = own.IsChecked == true;
                if (draft.Own[page] && !question.AllowMultiple)
                {
                    selected.Clear();
                    foreach (var other in optionControls.Where(c => c != own)) other.IsChecked = false;
                }
                text.IsVisible = draft.Own[page];
                updating = false; SaveDraft();
                if (text.IsVisible)
                {
                    text.Focus();
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => text.BringIntoView(), Avalonia.Threading.DispatcherPriority.Loaded);
                }
            };
            optionControls.Add(own);
        }
        text.TextChanging += (_, _) => { if (!updating) SaveDraft(); };
        panel.Children.Add(text);
        var body = new ScrollViewer { MaxHeight = 200, Content = panel, IsEnabled = !request.Delivering,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var skip = InteractionCard.Action(UiText.Get("Skip"), "SkipAnswers");
        async System.Threading.Tasks.Task Submit(bool skipped)
        {
            actions.IsEnabled = false; body.IsEnabled = false;
            try
            {
                await questions.SubmitAsync(request.Id, skipped
                    ? request.Questions.Select(_ => new UserAnswer([], null, false)).ToArray() : draft.Answers);
            }
            catch (Exception error)
            {
                Notice(UiText.Detail(UiText.Get("Could not deliver answers"), error.GetType().Name));
                actions.IsEnabled = true; body.IsEnabled = true;
            }
        }
        skip.Click += async (_, e) => { e.Handled = true; await Submit(true); };
        send.Click += async (_, e) => { e.Handled = true; await Submit(false); };
        actions.Children.Add(skip); navigation.Children.Add(send);
        return body;
    }
}
