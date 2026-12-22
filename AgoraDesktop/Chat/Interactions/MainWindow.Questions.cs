using System;
using System.Collections.Generic;
using System.Linq;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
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
        var send = InteractionAction(UiText.Get("Send"), "SendAnswers", true);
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
        var skip = InteractionAction(UiText.Get("Skip"), "SkipAnswers");
        async System.Threading.Tasks.Task Submit(bool skipped)
        {
            actions.IsEnabled = false; body.IsEnabled = false;
            try
            {
                await _runtime.Questions.SubmitAsync(request.Id, skipped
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
