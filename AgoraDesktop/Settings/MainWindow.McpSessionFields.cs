using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Fields = AgoraDesktop.MaterialFields;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private sealed class McpSessionFields
    {
        private sealed record Entry(TextBox Key, TextBox Value, Border Row);
        private readonly List<Entry> rows = [];
        private readonly IReadOnlyDictionary<string, string>? initial;
        private readonly Control empty;
        private readonly Button add;
        private readonly bool local;
        private readonly bool reduced;
        public StackPanel Group { get; }

        public McpSessionFields(bool local, IReadOnlyDictionary<string, string>? values, bool reduced)
        {
            this.local = local;
            this.reduced = reduced;
            initial = values;
            empty = McpEmpty("McpNoSecrets", local ? "No environment variables" : "No custom headers",
                local ? "Add only variables required by the command. Values are available for this session only."
                      : "Add only headers required by the server. Values are available for this session only.", RoundedIcons.Code);
            add = Page.Add("McpAddSecret", local ? "Add Variable" : "Add Header", () => Insert("", "", true));
            Group = Page.Group(local ? "Environment" : "Custom Headers", empty, add);
            if (values is null) return;
            foreach (var item in values) Insert(item.Key, item.Value, false);
        }

        public Dictionary<string, string> Read()
        {
            var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in rows)
            {
                string key = item.Key.Text?.Trim() ?? "";
                string value = item.Value.Text ?? "";
                if (key.Length == 0 && string.IsNullOrWhiteSpace(value)) continue;
                if (key.Length == 0 || !entries.TryAdd(key, local ? value : value.Trim()))
                    throw new ArgumentException(Get("Enter a unique name."));
            }
            return entries;
        }

        public bool Dirty
        {
            get
            {
                try
                {
                    var current = Read();
                    return current.Count != (initial?.Count ?? 0) ||
                        current.Any(pair => !initial!.TryGetValue(pair.Key, out var value) || pair.Value != value);
                }
                catch (ArgumentException) { return true; }
            }
        }

        private void Insert(string name, string value, bool animate)
        {
            var key = Fields.Input("McpSecretName", name);
            var secret = Fields.Input("McpSecretValue", value);
            var fields = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    Fields.Outlined(key, Get(local ? "Variable name" : "Header name")),
                    Fields.Outlined(secret, Get(local ? "Variable value" : "Header value"), true)
                }
            };
            var icon = SettingsControls.Glyph(RoundedIcons.Delete);
            icon.Bind(WebIcon.ForegroundProperty, icon.GetResourceObservable("Error"));
            var delete = MaterialControls.IconButton("McpDeleteSecret", Get(local ? "Delete Variable" : "Delete Header"), icon, 48);
            delete.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(delete, 1);
            var row = new Border
            {
                Name = "McpSecret", Padding = new Thickness(16, 12),
                Child = new Grid { ColumnDefinitions = new ColumnDefinitions("*,48"), ColumnSpacing = 16, Children = { fields, delete } }
            };
            row.Bind(Border.BackgroundProperty, row.GetResourceObservable("Tonal1"));
            var entry = new Entry(key, secret, row);
            delete.Click += (_, e) =>
            {
                e.Handled = true;
                if (!rows.Remove(entry)) return;
                Transition(row, false);
                if (rows.Count == 0) Transition(empty, true);
                UpdateCorners();
            };
            if (rows.Count == 0)
            {
                if (animate) Transition(empty, false);
                else Group.Children.Remove(empty);
            }
            rows.Add(entry);
            if (animate) Transition(row, true);
            else Group.Children.Insert(Group.Children.IndexOf(add), row);
            UpdateCorners();
        }

        private void UpdateCorners()
        {
            for (int i = 0; i < rows.Count; i++)
            {
                rows[i].Row.CornerRadius = i == 0 ? new CornerRadius(24, 24, 5, 5) : new CornerRadius(5);
                rows[i].Row.Margin = new Thickness(0, i == 0 ? 0 : 2, 0, 0);
            }
        }

        private readonly Dictionary<Control, FrameTimer> motions = new();

        // Clip the fully measured fields from the top. Setting MaxHeight on the
        // row itself reflows its children and cannot shrink below MinHeight.
        private sealed class Reveal : Decorator
        {
            public double Amount = 1;
            protected override Size MeasureOverride(Size availableSize)
            {
                var full = base.MeasureOverride(availableSize);
                return new Size(full.Width, full.Height * Amount);
            }

            protected override Size ArrangeOverride(Size finalSize)
            {
                Child?.Arrange(new Rect(0, 0, finalSize.Width, Child.DesiredSize.Height));
                return finalSize;
            }
        }

        // Removed fields leave the draft immediately, even if Save is pressed mid-transition.
        private void Transition(Control row, bool entering)
        {
            bool interrupted = motions.Remove(row, out var existing);
            existing?.Stop();
            var clip = row.Parent as Reveal;
            if (clip == null)
            {
                int index = Group.Children.IndexOf(row);
                if (index >= 0) Group.Children.RemoveAt(index);
                else index = row == empty ? 1 : Group.Children.IndexOf(add);
                clip = new Reveal { Child = row, ClipToBounds = true };
                Group.Children.Insert(index, clip);
            }
            row.IsHitTestVisible = entering && row != empty;
            row.IsEnabled = entering;
            if (reduced && !entering) { Group.Children.Remove(clip); clip.Child = null; return; }
            double from = interrupted ? clip.Opacity : entering ? 0 : 1;
            clip.Opacity = from;
            clip.Amount = reduced ? 1 : from;
            clip.InvalidateMeasure();
            var start = Stopwatch.GetTimestamp();
            var timer = new FrameTimer(Group, () =>
            {
                double fraction = Math.Min(1, Stopwatch.GetElapsedTime(start).TotalMilliseconds / 250);
                double amount = from + ((entering ? 1 : 0) - from) * MotionClock.Standard.Ease(fraction);
                clip.Opacity = amount;
                if (!reduced) { clip.Amount = amount; clip.InvalidateMeasure(); }
                if (fraction < 1) return;
                if (motions.Remove(row, out var clock)) clock.Stop();
                if (!entering) { Group.Children.Remove(clip); clip.Child = null; }
            });
            motions.Add(row, timer);
            timer.Start();
        }
    }
}
