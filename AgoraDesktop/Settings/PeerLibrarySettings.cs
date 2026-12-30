using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution.Sync;
using Agora.Storage;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.PeerSettingsLabels;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class PeerLibrarySettings(PeerSettingsPresentation view, LibraryGrants libraries, string pair, string? phoneTag)
{
    public Control Build() => Page.Group("Libraries",
        Category(1, Get("System Prompts"), RoundedIcons.Psychology),
        Category(2, Get("Skills"), RoundedIcons.Extension),
        Category(3, Get("Saved Memories"), RoundedIcons.Description),
        Category(4, Get("Active Memory"), RoundedIcons.Memory));

    private Control Category(int kind, string label, string icon)
    {
        var toggle = new ToggleButton
        {
            Name = "Library" + kind, Classes = { "materialSwitch" }, Padding = default,
            Content = new MaterialSwitch(), MinHeight = 32, CornerRadius = new CornerRadius(16),
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(toggle, label);
        bool selected = false, busy = false, pending = false;
        int revision = 0;
        var reviewButton = LibraryReviewAction(kind, label);
        var row = Page.Row("LibraryRow" + kind, label, Get("This device only"),
            icon, () => { }, toggle, tonal: false);
        var padding = row.Padding;
        var category = new Border
        {
            ClipToBounds = true,
            Child = new StackPanel { Children = { row, reviewButton } }
        };
        category.Bind(Border.BackgroundProperty, category.GetResourceObservable("Tonal1"));
        reviewButton.Click += async (_, e) =>
        {
            e.Handled = true;
            await Activate(true, explicitReview: true);
        };
        row.Click += async (_, _) => await Activate(true);
        bool SameTarget() => view.HasPair(pair);
        bool Current() => view.Current && row.IsLoaded && SameTarget();
        async Task RefreshStatus()
        {
            int request = ++revision;
            int status;
            try { status = await Task.Run(() => libraries.Status(pair, kind)); }
            catch (Exception) { status = 4; }
            if (!Current() || request != revision) return;
            selected = status != 0;
            pending = status == 3;
            row.Padding = pending ? new Thickness(padding.Left, padding.Top, padding.Right, 0) : padding;
            reviewButton.IsVisible = pending;
            toggle.IsChecked = selected;
            if (PeerSummary(row) is { } summary)
                summary.Text = Get(status switch
                {
                    0 => "This device only",
                    1 => "Waiting for the other device",
                    2 => "Shared with paired device",
                    3 => "Changes need your review",
                    _ => "Storage unavailable"
                });
        }
        view.ObserveLibrary(row, Current, () => busy ? Task.CompletedTask : view.Actions.RunAsync(RefreshStatus));
        MaterialControls.BindSwitch(toggle, () => selected, () => Activate(false));
        return category;

        Task Activate(bool allowReview, bool explicitReview = false) =>
            view.Actions.RunAsync(() => ActivateCore(allowReview, explicitReview));

        async Task ActivateCore(bool allowReview, bool explicitReview)
        {
            if (!Current() || busy) return;
            busy = true;
            bool reviewing = explicitReview || allowReview && pending;
            bool displayed = selected;
            try
            {
                await RefreshStatus();
                if (!Current()) return;
                if (reviewing || allowReview && pending)
                {
                    var review = await Task.Run(() => libraries.Review(pair, kind));
                    if (!Current()) return;
                    if (review != null) await ReviewVersion(review);
                    else view.Surface.Notice(Get("No pending conflicts"));
                    return;
                }
                if (displayed != selected) return;
                string message = Get("Stop syncing this category? Both devices keep their copies.");
                if (!selected)
                {
                    var (count, bytes) = await Task.Run(() => libraries.Preview(kind));
                    message = Get("Share with %1$s after approval on both devices? This includes %2$d local items (%3$d bytes), future edits by you and tools even in private chats, and confirmed deletions. Changes to selected prompts or Active Memory can affect future model requests. Both devices need the updated app.")
                        .Replace("%1$s", $"Android · {phoneTag}")
                        .Replace("%2$d", count.ToString()).Replace("%3$d", bytes.ToString())
                        + "\n\n" + Get("Sync resumes automatically whenever both switches are on.");
                }
                bool enable = !selected;
                if (Current() && await view.Surface.ConfirmAsync(label, message, enable ? "Share" : "Stop Sync",
                        view.ShowDialogAsync) && SameTarget())
                    await Task.Run(() => libraries.Set(pair, kind, enable));
            }
            catch (Exception) when (!view.Actions.Closing) { if (Current()) view.Surface.Notice(Get("Storage unavailable")); }
            finally
            {
                if (Current()) await RefreshStatus();
                busy = false;
            }
        }

        async Task ReviewVersion(LibraryReview first)
        {
            LibraryReview? review = first;
            bool stale = false;
            while (review != null && Current())
            {
                var dialog = new LibraryReviewDialog(review, kind, label, $"Android · {phoneTag}",
                    view.Surface.ReducedMotion, stale);
                var result = await view.ShowDialogAsync(dialog, dialog);
                if (result == null || !SameTarget()) return;
                stale = false;
                if (result == "save" && dialog.Choice is { } choice)
                {
                    var name = dialog.Rename;
                    if (await Task.Run(() => libraries.Resolve(pair, kind, review, choice.Ref, name))) return;
                    stale = true;
                }
                if (!Current()) return;
                int index = dialog.RequestedIndex;
                review = await Task.Run(() => libraries.Review(pair, kind, index));
            }
        }
    }

    private static Button LibraryReviewAction(int kind, string label)
    {
        var arrow = new MaterialIcon { Data = StreamGeometry.Parse(RoundedIcons.ArrowUpward), Width = 18, Height = 18,
            RenderTransform = new RotateTransform(Language == "ar" ? -90 : 90) };
        var caption = new TextBlock { Text = Get("Review"), FontSize = 14, LineHeight = 20,
            LetterSpacing = .1, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
        var action = new MaterialButton
        {
            Name = "ReviewLibrary" + kind, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(56, 4, 16, 16), Padding = new Thickness(16, 8),
            MinHeight = 40, MinWidth = 58, CornerRadius = new CornerRadius(20),
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { caption, arrow } }
        };
        action.Bind(Button.BackgroundProperty, action.GetResourceObservable("Selection"));
        action.Bind(Button.ForegroundProperty, action.GetResourceObservable("OnSelection"));
        AutomationProperties.SetName(action, Get("Review") + " · " + label);
        return action;
    }
}
