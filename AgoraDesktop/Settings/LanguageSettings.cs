using System;
using System.Collections.Generic;
using Agora.Storage;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class LanguageSettings(SettingValue<string?> language, ISettingsSurface surface, Page page,
    Action<Vector> changed)
{
    public void Render()
    {
        var previous = language.Read();
        var rows = new List<Control>();
        for (int row = 0; row < Languages.Length; row++)
        {
            var (code, name) = Languages[row];
            string title = code == "system" ? Get(name) : name;
            var radio = new MaterialRadioButton
            {
                Name = "LanguageChoice_" + code, IsChecked = Selection == code,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinHeight = 72, Padding = new Thickness(28, 12, 16, 12),
                CornerRadius = Page.GroupCorners(row, Languages.Length),
                Content = new TextBlock { Text = title, FontSize = 16, FontWeight = Selection == code ? FontWeight.Bold : FontWeight.Normal },
                GroupName = "AppLanguage"
            };
            AutomationProperties.SetName(radio, title);
            var card = new Border { Child = radio, ClipToBounds = true };
            card.Bind(Border.BackgroundProperty, card.GetResourceObservable("Tonal1"));
            radio.Click += (_, _) =>
            {
                if (Selection == code || !surface.IsCurrent(page) || !radio.IsLoaded) return;
                try { language.Save(previous, code); }
                catch (Exception error) { surface.Notice(error.Message); page.Body.Children.Clear(); Render(); return; }
                changed(page.Viewport.Offset);
            };
            rows.Add(card);
        }
        page.Body.Children.Add(Page.Group(Get("Language"), rows.ToArray()));
    }
}
