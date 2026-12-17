using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace AgoraDesktop;

// A click opens the desktop menu. Vertical dragging previews a new order,
// leaving the stored order untouched until the pointer is released.
internal static class ProviderReorder
{
    public static void Attach(Button row, Button handle, int index, int count, Action<int> move, Action menu)
    {
        IPointer? pointer = null;
        double start = 0;
        int target = index;
        Button[]? rows = null;
        CornerRadius corners = default;

        void Reset()
        {
            pointer = null;
            if (rows is null) return;
            foreach (var item in rows) item.RenderTransform = null;
            row.CornerRadius = corners;
            row.ZIndex = 0;
            rows = null;
        }

        handle.Click += (_, e) => { e.Handled = true; menu(); };
        handle.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (pointer is not null || count < 2 || !e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            start = e.GetPosition(row.Parent as Control).Y;
            pointer = e.Pointer;
        }, RoutingStrategies.Tunnel);
        handle.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (e.Pointer != pointer || row.Parent is not StackPanel group) return;
            double delta = e.GetPosition(group).Y - start;
            if (rows is null)
            {
                if (Math.Abs(delta) < 5) return;
                var items = group.Children.OfType<Button>().Take(count).ToArray();
                if (items.Length != count || items[index] != row) return;
                rows = items;
                corners = row.CornerRadius;
                row.CornerRadius = new CornerRadius(24);
                row.ZIndex = 2;
                e.Pointer.Capture(handle);
            }
            var bounds = row.Bounds;
            delta = Math.Clamp(delta, rows[0].Bounds.Top - bounds.Top, rows[^1].Bounds.Bottom - bounds.Bottom);
            target = index;
            while (target > 0 && bounds.Top + delta < rows[target - 1].Bounds.Center.Y) target--;
            while (target < count - 1 && bounds.Bottom + delta > rows[target + 1].Bounds.Center.Y) target++;
            for (int i = 0; i < count; i++)
            {
                double shift = i < index && i >= target ? bounds.Height + 2 :
                    i > index && i <= target ? -bounds.Height - 2 : 0;
                rows[i].RenderTransform = i == index ? new MatrixTransform(Matrix.CreateScale(1.02, 1.02) * Matrix.CreateTranslation(0, delta))
                    : shift == 0 ? null : new TranslateTransform(0, shift);
            }
        }, RoutingStrategies.Tunnel, true);
        handle.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (e.Pointer != pointer) return;
            bool dragging = rows is not null;
            Reset();
            if (!dragging) return;
            e.Handled = true;
            e.Pointer.Capture(null);
            if (target != index) move(target - index);
        }, RoutingStrategies.Tunnel, true);
        handle.PointerCaptureLost += (_, e) => { if (e.Pointer == pointer) Reset(); };
    }
}
