using System;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.UiText;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

internal sealed class ConversationSearchSettings(IConversationSearchSettings settings, DesktopSettingsStore preferences, IToolSettingsHost surface, Page page)
{
    public void Render()
    {
        var access = Page.Switch("AccessPastConversations", "Access Past Conversations",
            "Allow the model to search conversation history", SettingsSymbols.Message, () => settings.AccessPastConversations, () =>
            {
                if (!surface.IsCurrent(page)) return;
                try
                {
                    bool enabled = !settings.AccessPastConversations;
                    preferences.Update(root => root["accessPastConversations"] = enabled);
                    surface.ToolsChanged();
                }
                catch (Exception error) { surface.Notice(error.Message); }
            });
        access.MinHeight = 80;
        access.VerticalContentAlignment = VerticalAlignment.Center;
        page.Body.Children.Add(Page.Group("Access", access));

        static Button Method(string name, string title, string summary, string icon)
        {
            var keyword = new TextBlock { Text = Get("Keyword"), FontSize = 13, LineHeight = 18,
                FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
            keyword.Bind(TextBlock.ForegroundProperty, keyword.GetResourceObservable("Primary"));
            var row = Page.Row(name, Get(title), Get(summary), icon, () => { }, keyword);
            row.IsHitTestVisible = row.Focusable = false;
            return row;
        }
        var model = Method("ModelSearchMethod", "Model Search Method",
            "How the model searches past conversations via tool calls", SettingsSymbols.SavedSearch);
        ((WebIcon)((Grid)model.Content!).Children[0]).Data = ModelSearchGeometry();
        page.Body.Children.Add(Page.Group("Search Methods", model,
            Method("ManualSearchMethod", "Manual Search Method", "How the search bar in the drawer finds results", SettingsSymbols.ManageSearch)));
        page.Body.Children.Add(Page.Group("Advanced",
            SearchSlider("searchContextWindow", "Context messages per search hit", "%1$d messages", settings.SearchContextWindow, 4, 8),
            SearchSlider("searchMatchLimit", "Max search results", "%1$d hits", settings.SearchMatchLimit, 5, 6)));
    }

    private Border SearchSlider(string key, string title, string pattern, int stored, int step, int positions)
    {
        var label = new TextBlock { FontSize = 13, LineHeight = 18, Margin = new Thickness(0, 4, 0, 0) };
        label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("Muted"));
        var slider = new WebRangeSlider(true, surface.ReducedMotion) { Name = key, Minimum = 1, Maximum = positions,
            Value = (double)stored / step, Height = 48, Margin = new Thickness(0, 8, 0, 0) };
        Avalonia.Automation.AutomationProperties.SetName(slider, Get(title));
        int Current() => (int)Math.Round(slider.Value) * step;
        void Feedback() => label.Text = Get(pattern).Replace("%1$d", Current().ToString());
        void Commit()
        {
            int next = Current();
            if (next == stored || !surface.IsCurrent(page) || !slider.IsLoaded) return;
            try
            {
                preferences.Update(root => root[key] = next);
                stored = next;
            }
            catch (Exception error) { surface.Notice(error.Message); slider.Value = (double)stored / step; }
        }
        Feedback();
        slider.ValueChanged += (_, _) => Feedback();
        slider.AddHandler(InputElement.PointerReleasedEvent, (_, _) => Commit(), RoutingStrategies.Bubble, handledEventsToo: true);
        slider.KeyUp += (_, _) => Commit();
        slider.LostFocus += (_, _) => Commit();
        return MaterialFields.FieldGroup(key + "Row", CompareTextPath, new StackPanel
            { Children = { MaterialFields.FieldHeading(title), label, slider } });
    }

    // Compose ModelSearchIcon layers, its circular cutout, and the shifted lens.
    private static Geometry ModelSearchGeometry()
    {
        var layers = StreamGeometry.Parse(SearchLayersPath);
        layers.Transform = new MatrixTransform(new Matrix(.85, 0, 0, .85, -2.407, 3.634));
        var lens = StreamGeometry.Parse(SearchLensPath);
        lens.Transform = new TranslateTransform(0, 2.5);
        var clipped = new CombinedGeometry(GeometryCombineMode.Exclude, layers, new EllipseGeometry(new Rect(7, 6.5, 14, 14)));
        return new CombinedGeometry(GeometryCombineMode.Union, clipped, lens);
    }

    private const string SearchLayersPath = "M12.6 18.06c-.36.28-.87.28-1.23 0l-6.15-4.78c-.36-.28-.86-.28-1.22 0-.51.4-.51 1.17 0 1.57l6.76 5.26c.72.56 1.73.56 2.46 0l6.76-5.26c.51-.4.51-1.17 0-1.57l-.01-.01c-.36-.28-.86-.28-1.22 0l-6.15 4.79zm.63-3.02l6.76-5.26c.51-.4.51-1.18 0-1.58l-6.76-5.26c-.72-.56-1.73-.56-2.46 0L4.01 8.21c-.51.4-.51 1.18 0 1.58l6.76 5.26c.72.56 1.74.56 2.46-.01z";

    private const string SearchLensPath = "M19.88,18.29l-3.12-3.12c-0.86,0.56-1.89,0.88-3,0.82 c-2.37-0.11-4.4-1.96-4.72-4.31C8.6,8.33,11.49,5.5,14.87,6.07c1.95,0.33,3.57,1.85,4,3.78c0.33,1.46,0.01,2.82-0.7,3.9l3.13,3.13 c0.39,0.39,0.39,1.02,0,1.41l0,0C20.91,18.68,20.27,18.68,19.88,18.29z M17,11c0-1.65-1.35-3-3-3s-3,1.35-3,3s1.35,3,3,3 S17,12.65,17,11z";

    private const string CompareTextPath = "M10,23L10,21L5,21Q4.175,21 3.5875,20.4125Q3,19.825 3,19L3,5Q3,4.175 3.5875,3.5875Q4.175,3 5,3L10,3L10,1L12,1L12,23L10,23ZM5,19L10,19L10,17L7,17L7,15L10,15L10,13L7,13L7,11L10,11L10,9L7,9L7,7L10,7L10,5L5,5Q5,5 5,5Q5,5 5,5L5,19Q5,19 5,19Q5,19 5,19ZM14,5L14,3L19,3Q19.825,3 20.4125,3.5875Q21,4.175 21,5L21,19Q21,19.825 20.4125,20.4125Q19.825,21 19,21L14,21L14,19L19,19Q19,19 19,19Q19,19 19,19L19,5Q19,5 19,5Q19,5 19,5L14,5ZM14,13L14,11L17,11L17,13L14,13ZM14,9L14,7L17,7L17,9L14,9ZM10,12L10,12L10,12L10,12Q10,12 10,12Q10,12 10,12L10,12Q10,12 10,12Q10,12 10,12Z";
}
