using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

public partial class MainWindow
{
    private bool _mediaEditorActive;

    private async void TryOpenMediaEditor()
    {
        if (_windowClosed || _mediaEditorActive || _pageDialog is not null || _attachmentViewer is not null || ComposerLocked) return;
        var item = ComposerHost.Session.Draft.Attachments.FirstOrDefault(value => value.State == "selecting");
        if (item is null) return;
        var composer = ComposerHost.Session;
        _mediaEditorActive = true;
        try { await EditComposerMediaAsync(composer, item); }
        catch (Exception error)
        {
            if (composer.Current && !_windowClosed && !_closingRuntime)
                Notice(UiText.Detail(UiText.Get("Could not edit attachment"), error.GetType().Name));
        }
        finally
        {
            _mediaEditorActive = false;
            // A queued refresh can still show the just-applied selection. Wait for
            // its owner notification instead of immediately reopening that dialog.
            if (!_windowClosed && !_closingRuntime && (composer != ComposerHost.Session ||
                !composer.Draft.Attachments.Any(a => a.Id == item.Id && a.State == "selecting")))
                Dispatcher.UIThread.Post(TryOpenMediaEditor, DispatcherPriority.Background);
        }
    }

    private async Task EditComposerMediaAsync(ComposerSession editor, DraftAttachment item)
    {
        if (_pageDialog is not null) return;
        bool pdf = item.Type == "pdf";
        var dialog = new MaterialPageDialog(pdf ? UiText.Get("Select PDF Pages") : UiText.Get("Extract Video Frames"), ReducedMotion);
        var body = new StackPanel { Name = "AttachmentEditorBody" };
        TextBlock Label(string text, string? name = null)
        {
            var label = new TextBlock { Name = name, Text = text, FontSize = 13, LineHeight = 19, TextWrapping = TextWrapping.Wrap };
            label.Bind(ForegroundProperty, this.GetResourceObservable("Muted")); return label;
        }
        var error = Label("", "AttachmentEditorError"); error.IsVisible = false;
        error.Bind(ForegroundProperty, this.GetResourceObservable("Error"));
        var cancel = MaterialControls.DialogAction("Cancel", "CancelAttachmentEditor");
        var apply = MaterialControls.DialogAction("", "ApplyAttachmentEditor");
        apply.Bind(BackgroundProperty, this.GetResourceObservable("Primary"));
        apply.Bind(ForegroundProperty, this.GetResourceObservable("OnPrimary"));
        var selected = Enumerable.Range(0, Math.Min(5, item.PageCount ?? 0)).ToHashSet();
        int frames = NativeDraftMediaProcessor.DefaultFrameCount(item.DurationMs ?? 0);
        long intervalMs = (item.DurationMs ?? 0) / Math.Max(2, frames);
        if (pdf)
        {
            body.Children.Add(Label($"{item.PageCount} pages"));
            var summary = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var count = Label("", "SelectedPdfPageCount"); count.VerticalAlignment = VerticalAlignment.Center;
            var toggleAll = MaterialControls.DialogAction("Select All", "ToggleAllPdfPages");
            summary.Children.Add(count); Grid.SetColumn(toggleAll, 1); summary.Children.Add(toggleAll); body.Children.Add(summary);
            var pages = new UniformGrid { Name = "PdfPageGrid", Columns = 3 };
            var checks = new List<CheckBox>();
            void Refresh()
            {
                count.Text = UiText.Format("%1$d selected", selected.Count);
                ((TextBlock)toggleAll.Content!).Text = selected.Count == item.PageCount ? UiText.Get("Deselect All") : UiText.Get("Select All");
                ((TextBlock)apply.Content!).Text = UiText.Format("Send %1$d pages", selected.Count);
                apply.IsEnabled = selected.Count > 0;
                AutomationProperties.SetName(apply, UiText.Format("Send %1$d pages", selected.Count));
            }
            for (int index = 0; index < (item.Previews?.Count ?? 0); index++)
            {
                int page = index;
                var content = new Grid();
                var preview = new MaterialButton { Name = "PreviewPdfPage", Tag = page, Padding = new Thickness(0), MinHeight = 0,
                    CornerRadius = new CornerRadius(0), Classes = { "attachmentThumbnail" },
                    Content = new AttachmentPreviewImage(item.Previews![page], System.IO.Path.Combine(_runtime.Paths.Root, "media"), false, ReducedMotion) };
                AutomationProperties.SetName(preview, UiText.Format("Page %1$d", page + 1));
                preview.Click += async (_, _) => await OpenAttachmentViewerAsync(item.Previews!.Select(path => new MessageAttachment(path, item.FileName, "image", false)).ToArray(),
                    page, System.IO.Path.Combine(_runtime.Paths.Root, "media"), dialog);
                content.Children.Add(preview);
                var number = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 2), Margin = new Thickness(4),
                    HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Child = Label((page + 1).ToString(CultureInfo.InvariantCulture)) };
                number.Bind(BackgroundProperty, this.GetResourceObservable("SurfaceContainer")); content.Children.Add(number);
                var border = new Border { Name = "PdfPage", CornerRadius = new CornerRadius(6), ClipToBounds = true, Margin = new Thickness(2), Child = content };
                var check = new MaterialCheckBox { Name = "SelectPdfPage", Tag = page, Width = 20, Height = 20, MinWidth = 20, MinHeight = 20,
                    Padding = new Thickness(0), Classes = { "pdfPageChoice" }, Margin = new Thickness(4), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                    IsChecked = selected.Contains(page) };
                AutomationProperties.SetName(check, UiText.Format("Page %1$d", page + 1));
                void Paint() { border.BorderThickness = new Thickness(check.IsChecked == true ? 2 : 1); border.Bind(Border.BorderBrushProperty,
                    this.GetResourceObservable(check.IsChecked == true ? "Primary" : "OutlineVariant")); }
                check.IsCheckedChanged += (_, _) => { if (check.IsChecked == true) selected.Add(page); else selected.Remove(page); Paint(); Refresh(); };
                content.Children.Add(check); checks.Add(check); Paint();
                pages.Children.Add(border);
                border.SizeChanged += (_, _) => { double height = border.Bounds.Width / .75; if (Math.Abs(border.Height - height) > .1 || double.IsNaN(border.Height)) border.Height = height; };
            }
            toggleAll.Click += (_, _) => { bool all = selected.Count != item.PageCount; foreach (var check in checks) check.IsChecked = all; };
            body.Children.Add(new ScrollViewer { Name = "PdfGridViewport", MaxHeight = 320, Content = pages,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }); Refresh();
        }
        else
        {
            long seconds = (item.DurationMs ?? 0) / 1000;
            body.Children.Add(Label(UiText.Format("Duration: %1$s", $"{seconds / 60}:{seconds % 60:00}")));
            body.Children.Add(new Border { Height = 120, CornerRadius = new CornerRadius(8), ClipToBounds = true,
                Child = new AttachmentVideoPlayer(item.StagedPath, System.IO.Path.Combine(_runtime.Paths.Root, "media"), ReducedMotion, preview: true), Name = "VideoEditPreview" });
            var modes = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,*"), Margin = new Thickness(0, 12) };
            var byCount = MaterialControls.DialogAction("By Frame Count", "VideoCountMode");
            var byInterval = MaterialControls.DialogAction("By Interval", "VideoIntervalMode");
            byCount.HorizontalAlignment = byInterval.HorizontalAlignment = HorizontalAlignment.Stretch;
            modes.Children.Add(byCount); Grid.SetColumn(byInterval, 2); modes.Children.Add(byInterval); body.Children.Add(modes);
            var countInput = new MaterialTextField { Name = "VideoFrameCount", Text = frames.ToString(CultureInfo.InvariantCulture),
                Padding = new Thickness(12), FontSize = 13 };
            AutomationProperties.SetName(countInput, UiText.Get("Frame count"));
            var slider = new MaterialRangeSlider(true, ReducedMotion) { Name = "VideoFrameInterval", Minimum = 1, Maximum = Math.Max(1, Math.Min(seconds, 30)),
                Value = Math.Max(1, seconds / frames) };
            AutomationProperties.SetName(slider, UiText.Get("Seconds between frames"));
            var fieldLabel = Label("", "VideoConfigurationLabel"); fieldLabel.Bind(ForegroundProperty, this.GetResourceObservable("Primary"));
            var details = Label("", "VideoFrameDetails");
            var field = new StackPanel { Spacing = 8 }; field.Children.Add(fieldLabel); field.Children.Add(countInput); field.Children.Add(slider);
            body.Children.Add(field); body.Children.Add(details);
            bool countMode = true;
            void Refresh()
            {
                bool valid;
                if (countMode)
                {
                    valid = int.TryParse(countInput.Text, NumberStyles.None, CultureInfo.InvariantCulture, out frames) && frames >= 2;
                    intervalMs = (item.DurationMs ?? 0) / Math.Max(2, frames);
                    fieldLabel.Text = UiText.Format("%1$d frames", valid ? frames : 2);
                    details.Text = UiText.Format("~%1$s between frames", intervalMs < 1000 ? intervalMs + "ms" : Math.Round(intervalMs / 1000d) + "s");
                }
                else
                {
                    long secondsApart = (long)Math.Round(slider.Value); intervalMs = secondsApart * 1000;
                    frames = (int)Math.Clamp(seconds / secondsApart, 2, int.MaxValue); valid = true;
                    fieldLabel.Text = UiText.Format("Interval: %1$ds", secondsApart); details.Text = UiText.Format("%1$d frames", frames);
                }
                countInput.IsVisible = countMode; slider.IsVisible = !countMode;
                byCount.Bind(BackgroundProperty, this.GetResourceObservable(countMode ? "PrimaryContainer" : "SurfaceVariant"));
                byInterval.Bind(BackgroundProperty, this.GetResourceObservable(countMode ? "SurfaceVariant" : "PrimaryContainer"));
                byCount.Bind(ForegroundProperty, this.GetResourceObservable(countMode ? "OnPrimaryContainer" : "Primary"));
                byInterval.Bind(ForegroundProperty, this.GetResourceObservable(countMode ? "Primary" : "OnPrimaryContainer"));
                apply.IsEnabled = valid; ((TextBlock)apply.Content!).Text = UiText.Format("Extract %1$d frames", valid ? frames : 2);
                AutomationProperties.SetName(apply, UiText.Format("Extract %1$d frames", valid ? frames : 2));
            }
            countInput.TextChanging += (_, _) => Refresh(); slider.ValueChanged += (_, _) => Refresh();
            byCount.Click += (_, _) => { countMode = true; Refresh(); }; byInterval.Click += (_, _) => { countMode = false; Refresh(); }; Refresh();
        }
        cancel.Click += (_, _) => dialog.Dismiss();
        bool applying = false;
        apply.Click += async (_, _) =>
        {
            if (!apply.IsEnabled || applying) return;
            applying = true; dialog.CanDismiss = false;
            try
            {
                bool applied = pdf
                    ? editor.SelectPdf(item, selected.Order().ToArray())
                    : await editor.SelectVideoAsync(item, frames, intervalMs);
                dialog.CanDismiss = true;
                dialog.Dismiss(applied ? "apply" : "stale");
            }
            catch (Exception failure) { error.Text = failure.Message; error.IsVisible = true; }
            finally { applying = false; dialog.CanDismiss = true; }
        };
        dialog.Section.Children.Add(body); dialog.Section.Children.Add(error);
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(apply); dialog.Section.Children.Add(dialog.Footer);
        var outcome = await OpenPageDialogAsync(dialog, dialog);
        if (outcome is not ("apply" or "stale") && !_windowClosed && !_closingRuntime && editor.Current)
            editor.Remove(item);
    }
}
