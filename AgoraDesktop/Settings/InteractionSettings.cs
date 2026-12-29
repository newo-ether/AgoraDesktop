using System;
using System.Collections.Generic;
using System.Linq;
using Agora.Execution;
using Agora.Storage;
using Avalonia.Controls;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class InteractionSettings(DesktopSettingsStore preferences, IToolSettingsHost surface, Page page, int minutes)
{
    private const string InteractionHelpPath = "M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10s10 -4.48 10 -10S17.52 2 12 2ZM12 20c-4.41 0 -8 -3.59 -8 -8s3.59 -8 8 -8s8 3.59 8 8s-3.59 8 -8 8ZM11 16h2v2h-2ZM12.61 6.04c-2.06 -0.3 -3.88 0.97 -4.43 2.79c-0.18 0.58 0.26 1.17 0.87 1.17h0.2c0.41 0 0.74 -0.29 0.88 -0.67c0.32 -0.89 1.27 -1.5 2.3 -1.28c0.95 0.2 1.65 1.13 1.57 2.1c-0.1 1.34 -1.62 1.63 -2.45 2.88c0 0.01 -0.01 0.01 -0.01 0.02c-0.01 0.02 -0.02 0.03 -0.03 0.05c-0.09 0.15 -0.18 0.32 -0.25 0.5c-0.01 0.03 -0.03 0.05 -0.04 0.08c-0.01 0.02 -0.01 0.04 -0.02 0.07c-0.12 0.34 -0.2 0.75 -0.2 1.25h2c0 -0.42 0.11 -0.77 0.28 -1.07c0.02 -0.03 0.03 -0.06 0.05 -0.09c0.08 -0.14 0.18 -0.27 0.28 -0.39c0.01 -0.01 0.02 -0.03 0.03 -0.04c0.1 -0.12 0.21 -0.23 0.33 -0.34c0.96 -0.91 2.26 -1.65 1.99 -3.56c-0.24 -1.74 -1.61 -3.21 -3.35 -3.47Z";

    public void Render()
    {
        bool Enabled()
        {
            var root = preferences.Read().Element;
            return !root.TryGetProperty("askUserEnabled", out var enabled) || enabled.ValueKind != System.Text.Json.JsonValueKind.False;
        }

        var rows = new List<Control>
        {
            Page.Switch("SettingsAskUser", Get("Let the assistant ask me"), Get("Gives the model a tool to ask you a question and wait for your choice"),
                InteractionHelpPath, Enabled, () =>
                {
                    if (!surface.IsCurrent(page)) return;
                    bool enable = !Enabled();
                    try { preferences.Update(root => root["askUserEnabled"] = enable); surface.ToolsChanged(); }
                    catch (Exception error) { surface.Notice(error.Message); }
                })
        };
        {
            var presets = DesktopRuntime.QuestionTimeouts;
            rows.Add(new DesktopSettingsSlider("SettingsQuestionTimeout", Get("Timeout"),
                Get("How long to wait for a blocking question set. Unanswered questions are skipped when time runs out."),
                RoundedIcons.Timer, 0, presets.Count - 1, presets.ToList().IndexOf(minutes), true, surface.ReducedMotion,
                index => Get("%1$d min").Replace("%1$d", presets[(int)Math.Round(index)].ToString()), index =>
                {
                    if (!surface.IsCurrent(page)) return;
                    int next = presets[(int)Math.Round(index)];
                    try { preferences.Update(root => root["askUserTimeoutMinutes"] = next); minutes = next; }
                    catch (Exception error) { surface.Notice(error.Message); page.Body.Children.Clear(); Render(); }
                }));
        }
        rows[0].MinHeight = 80;
        page.Body.Children.Add(Page.Group(Get("Interaction"), rows.ToArray()));
    }
}
