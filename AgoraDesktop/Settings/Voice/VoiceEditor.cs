using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Fields = AgoraDesktop.MaterialFields;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;
using static AgoraDesktop.VoiceFields;

namespace AgoraDesktop;

internal sealed class VoiceEditor(IVoiceProfiles profiles, IVoiceSettingsHost surface, VoicePreview preview)
{
    private Page? active;
    private Func<bool>? _voiceEditorChanged;

    public bool GuardNavigation(Action proceed)
    {
        if (active is not { } page || !surface.IsCurrent(page) || _voiceEditorChanged?.Invoke() != true) return false;
        if (!surface.DialogOpen) _ = ConfirmDiscard();
        return true;
        async Task ConfirmDiscard()
        {
            if (await SettingsConfirmation.Compact(surface.ReducedMotion, Get("Unsaved changes"), Get("You have unsaved changes. Discard them?"), "Keep editing", "Discard").ShowAsync(surface.ShowAsync)
                && surface.IsCurrent(page))
            {
                _voiceEditorChanged = null;
                proceed();
            }
        }
    }

    public void Open(bool output, VoiceProfile original, bool create, Action back)
    {
        string title = output ? create ? "Add Synthesizer" : "Edit Synthesizer" : create ? "Add Recognizer" : "Edit Recognizer";
        Page? page = null;
        page = active = surface.VoiceSection("editor", title, () =>
        {
            if (page != null && surface.IsCurrent(page) && !GuardNavigation(back)) back();
        });
        var save = SettingsControls.Action(RoundedIcons.Save, Get("Save"));
        save.Name = "VoiceSave";
        page.HeaderActions.Children.Add(save);

        var edit = profiles.BeginEdit(output, original, create);
        var draft = original;
        var preset = VoicePreset.Lookup(output, draft.PresetId);
        string? oldSecret = null;
        bool knownKey;
        try { knownKey = !create && profiles.HasVoiceKey(output, original); }
        catch { knownKey = false; }
        bool SameServer() => draft.BaseUrl.TrimEnd('/') == original.BaseUrl.TrimEnd('/') && draft.Protocol == original.Protocol;
        bool SavedKey()
        {
            try { return original.Cloud && edit.SelectSavedKey(preset.Id); }
            catch { return false; }
        }
        bool saved = SavedKey();
        bool useSaved = create && saved;
        bool initialSaved = useSaved;
        string? EffectiveKey() => useSaved ? null : oldSecret;
        bool CanSave() => !draft.Cloud || (Uri.TryCreate(draft.BaseUrl, UriKind.Absolute, out var url)
            && url.Scheme is "http" or "https" && url.UserInfo == "" && url.Query == "" && url.Fragment == ""
            && draft.Model.Trim().Length != 0 && (preset.Id == "custom" || useSaved && edit.CanReuse(draft) || !string.IsNullOrWhiteSpace(EffectiveKey())
                || (knownKey && SameServer() && EffectiveKey() is null && !useSaved)));
        VoiceProfile Build()
        {
            var name = draft.Name.Trim();
            if (name == "") name = draft.Cloud ? preset.DefaultName ?? draft.Model.Trim() :
                Get(output ? "System Synthesizer" : "System Recognizer");
            return draft with { Name = name, BaseUrl = draft.BaseUrl.Trim().TrimEnd('/'), Model = draft.Model.Trim(),
                Voice = draft.Voice.Trim(), Vocabulary = draft.Vocabulary.Trim() };
        }
        Func<bool> changed = () => draft != original || oldSecret != null || useSaved != initialSaved;
        _voiceEditorChanged = changed;
        page.DetachedFromVisualTree += (_, _) =>
        {
            if (ReferenceEquals(_voiceEditorChanged, changed)) _voiceEditorChanged = null;
            if (active == page) active = null;
            oldSecret = null;
            edit.Dispose();
        };
        save.Click += (_, _) =>
        {
            if (!surface.IsCurrent(page) || active != page || !CanSave()) return;
            try
            {
                if (!edit.TrySave(Build(), EffectiveKey(), useSaved))
                {
                    surface.Notice(Get("Failed to submit. Please try again."));
                    return;
                }
                _voiceEditorChanged = null;
                surface.VoiceChanged();
                back();
            }
            catch (Exception error) { surface.Notice(Get(error.Message)); }
        };

        Button? test = null;
        void Validate()
        {
            save.IsEnabled = CanSave();
            if (test is not null) test.IsEnabled = save.IsEnabled;
        }
        Control Field(string id, string label, string icon, string initial, Action<string> changed, string? hint = null,
            (string Id, string Label)[]? presets = null, bool secret = false, string? support = null)
        {
            var input = Fields.Input(id, initial, hint);
            input.TextChanging += (_, _) => { if (surface.IsCurrent(page)) { changed(input.Text ?? ""); Validate(); } };
            var box = Fields.Outlined(input, Get(label), secret);
            Control content = box;
            if (presets is { Length: > 0 })
            {
                var down = MaterialControls.IconButton(id + "Presets", Get(id == "VoiceName" ? "Voice Presets" : "Model Presets"),
                    SettingsControls.Glyph(RoundedIcons.KeyboardArrowDown, 24), 40);
                down.VerticalAlignment = VerticalAlignment.Center;
                down.HorizontalAlignment = HorizontalAlignment.Right;
                down.Margin = new Thickness(0, 0, 8, 0);
                input.Padding = new Thickness(15, 0, 52, 0);
                down.Click += (_, _) => { if (surface.IsCurrent(page) && down.IsLoaded) surface.ShowMenu(down, presets.Select((option, i) => new WebMenuItem(id + i,
                    option.Label, "", () => input.Text = option.Id, Selected: input.Text == option.Id)).ToArray()); };
                content = new Grid { Children = { box, down } };
            }
            if (support != null)
            {
                var note = new TextBlock { Text = Get(support), FontSize = 12, LineHeight = 16,
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16, 4, 16, 0) };
                note.Bind(TextBlock.ForegroundProperty, note.GetResourceObservable("Muted"));
                content = new StackPanel { Children = { content, note } };
            }
            var glyph = SettingsControls.Glyph(icon);
            glyph.VerticalAlignment = VerticalAlignment.Top;
            glyph.Margin = new Thickness(0, 16, 0, 0);
            glyph.Bind(WebIcon.ForegroundProperty, glyph.GetResourceObservable("Primary"));
            Grid.SetColumn(content, 2);
            var row = new Border { Padding = new Thickness(16, 20, 16, 16),
                Child = new Grid { ColumnDefinitions = new ColumnDefinitions("24,16,*"), Children = { glyph, content } } };
            row.Bind(Border.BackgroundProperty, row.GetResourceObservable("Tonal1"));
            return row;
        }

        void Render()
        {
            if (!surface.IsCurrent(page)) return;
            page.Body.Children.Clear();
            if (draft.Cloud)
            {
                var connection = new List<Control>
                {
                    VoiceDropdown(surface, page, "VoiceProvider", "Provider", "Presets fill in the endpoint and model", RoundedIcons.Api, preset.Id,
                        VoicePreset.Options(output).Select(p => (p.Id, p.Label)).ToArray(), selected =>
                        {
                            if (selected == preset.Id) return;
                            preset = VoicePreset.Lookup(output, selected);
                            draft = draft with { PresetId = selected, Protocol = preset.Protocol, BaseUrl = preset.Url,
                                Model = preset.Models.FirstOrDefault() ?? "", Voice = preset.Voices.FirstOrDefault().Id ?? "" };
                            oldSecret = null;
                            saved = SavedKey();
                            useSaved = saved;
                            Render();
                        }),
                    Field("VoiceEndpoint", "Base URL", RoundedIcons.Link, draft.BaseUrl, value => draft = draft with { BaseUrl = value.Trim() })
                };
                if (saved)
                    connection.Add(Page.Switch("VoiceReuseKey", Get("Use saved %1$s key").Replace("%1$s", preset.Provider),
                        "Reuse the key from your Provider settings", RoundedIcons.Key, () => useSaved,
                        () => { useSaved = !useSaved; Render(); }));
                if (!useSaved)
                    connection.Add(Field("VoiceApiKey", "API Key", RoundedIcons.Key, oldSecret ?? "", value => oldSecret = value,
                        knownKey && SameServer() && oldSecret is null ? "••••••••" : null, secret: true));
                if (preset.Protocol != "deepseek")
                    connection.Add(Field("VoiceModel", "Model ID", RoundedIcons.Tag, draft.Model,
                        value => draft = draft with { Model = value }, presets: preset.Models.Select(model => (model, model)).ToArray()));
                page.Body.Children.Add(Page.Group("Connection", connection.ToArray()));
            }
            var rows = new List<Control>();
            if (output)
            {
                if (draft.Cloud)
                    rows.Add(Field("VoiceName", "Voice", VoiceIcons.RecordVoiceOver, draft.Voice,
                        value => draft = draft with { Voice = value }, presets: preset.Voices));
                else
                {
                    var voices = CallAudio.InstalledVoices();
                    rows.Add(VoiceDropdown(surface, page, "SystemVoice", "Voice", "Speaker voice used for speech synthesis", VoiceIcons.RecordVoiceOver, draft.Voice,
                        [("", "System Default"), .. voices.Select(name => (name, name))],
                        value => { draft = draft with { Voice = value }; Render(); }));
                }
                if (!draft.Cloud || preset.Protocol is "openai" or "elevenlabs")
                {
                    static string Speed(double value) => value.ToString("0.0#", CultureInfo.InvariantCulture) + "x";
                    rows.Add(VoiceDropdown(surface, page, "VoiceSpeed", "Speed", "Playback rate for generated speech", RoundedIcons.Speed,
                        Speed(draft.Speed), new[] { .75, .9, 1, 1.15, 1.25, 1.5, 1.75, 2 }.Select(n => (Speed(n), Speed(n))).ToArray(),
                        value => { draft = draft with { Speed = double.Parse(value[..^1], CultureInfo.InvariantCulture) }; Render(); }));
                }
            }
            if (!output || !draft.Cloud || preset.Protocol == "dashscope")
                rows.Add(VoiceDropdown(surface, page, "VoiceLanguage", "Language", output ? "Optional language hint for pronunciation" :
                    "A fixed language can improve accuracy", RoundedIcons.Translate, draft.Language, VoiceLanguages(),
                    value => { draft = draft with { Language = value }; Render(); }));
            if (!output && draft.Cloud)
                rows.Add(Field("VoiceVocabulary", "Vocabulary", RoundedIcons.EditNote, draft.Vocabulary,
                    value => draft = draft with { Vocabulary = value },
                    support: "Names and terms to favor, separated by commas. Ignored by providers without hint support."));
            if (!output && !draft.Cloud && !DesktopPlatform.Current.AlwaysRecognizesOffline)
                rows.Add(Page.Switch("VoiceOffline", "Prefer On-Device", "Use Windows speech recognition without uploading recordings",
                    VoiceIcons.WifiOff, () => draft.PreferOffline, () => draft = draft with { PreferOffline = !draft.PreferOffline }));
            rows.Add(Field("VoiceLabel", "Name", RoundedIcons.Label, draft.Name, value => draft = draft with { Name = value },
                draft.Cloud ? preset.DefaultName ?? draft.Model : Get(output ? "System Synthesizer" : "System Recognizer")));
            test = preview.Row(page, output, Build, EffectiveKey, () => useSaved ? edit : null);
            rows.Add(test);
            page.Body.Children.Add(Page.Group(output ? "Playback" : "Recognition", rows.ToArray()));
            Validate();
        }
        Render();
    }
}
