using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class MessageMountTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal async Task CheckMessageMountAsync()
    {
        var shell = Find<Grid>("Shell");
        var column = new StackPanel { Width = 240, IsHitTestVisible = false, Opacity = 0 };
        shell.Children.Add(column);
        try
        {
            // Zero budget forces one row per dispatcher turn, without sleeps.
            var mount = new MessageBatchMount(column, budgetMs: 0);
            var errors = new List<Exception>();
            int commits = 0;
            void Commit() => commits++;
            var failed = new InvalidDataException("fixture");
            mount.Start(2, index => index == 1 ? throw failed : new Border(), Commit, errors.Add);
            Check(mount.Active && column.Children.Count == 1, "A fresh message batch yields after its first row");
            Check(!await mount.Completion.WaitAsync(Limit) && !mount.Active &&
                errors.Single() == failed && commits == 0, "Posted row failure settles the original waiter without committing");

            var replacement = new Border();
            mount.Start(2, index =>
            {
                if (index == 1) mount.Start(1, _ => replacement, Commit, errors.Add);
                return new Border();
            }, Commit, errors.Add);
            var superseded = mount.Completion;
            Check(!await superseded.WaitAsync(Limit) && await mount.Completion.WaitAsync(Limit) &&
                column.Children.Single() == replacement && commits == 1, "Reentrant selection publishes only the replacement batch");

            mount.Start(3, _ => new Border(), Commit, errors.Add);
            var cancelled = mount.Completion;
            mount.Cancel();
            mount.Start(3, index => new Border { Tag = index }, Commit, errors.Add);
            Check(!await cancelled.WaitAsync(Limit) && await mount.Completion.WaitAsync(Limit) &&
                column.Children.Select(c => c.Tag).SequenceEqual(new object[] { 0, 1, 2 }) &&
                commits == 2 && errors.Count == 1, "A queued continuation after cancellation cannot append to a new visit");
            column.Children.Clear();
            await CheckOffsetOwnershipAsync(column);
        }
        finally { shell.Children.Remove(column); }
    }

    private async Task CheckOffsetOwnershipAsync(StackPanel column)
    {
        var mounted = new Dictionary<string, (StoredMessage Row, MessageEntrance Control)>();
        var markdown = new Dictionary<(string Row, int Segment), MarkdownView>();
        var layout = new MessageLayout(Find<ScrollViewer>("MessageScroll"), column, mounted);
        static StoredMessage Message(string run) =>
            new("same-id", "chat", null, run, 0, StoredMessageRole.Model, StoredMessageStatus.Success, 1);

        var area = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Width = 220, Height = 28, Content = new Border { Width = 800, Height = 16 }
        };
        var control = new MessageEntrance(area, false, false);
        var first = Message("first");
        var next = Message("next");
        layout.Reset("chat", 1, [first]);
        mounted[first.Id] = (first, control);
        column.Children.Add(control);
        window.UpdateLayout();
        void Save()
        {
            area.Offset = new Vector(100, 0);
            window.UpdateLayout();
            layout.SaveHorizontalPositions(first.Id, control);
            area.Offset = default;
        }
        Task Restore() => layout.RestoreHorizontalPositionsAsync(first.Id, control, markdown, CancellationToken.None);

        Save();
        layout.Reset("chat", 1, [first]);
        await Restore().WaitAsync(Limit);
        Check(area.Offset.X == 100, "A live row retains its horizontal position through an ordinary layout");

        Save();
        var pending = Restore();
        layout.Reset("chat", 2, [first]);
        await pending.WaitAsync(Limit);
        Check(area.Offset.X == 0, "A same-name page reopening invalidates an already posted restore");

        Save();
        layout.Reset("chat", 2, [next]);
        area.Offset = new Vector(150, 0);
        layout.SaveHorizontalPositions(first.Id, control);
        area.Offset = default;
        mounted[first.Id] = (next, control);
        await Restore().WaitAsync(Limit);
        Check(area.Offset.X == 0, "A replaced run cannot inherit a saved offset or a late sample from the old row");
    }
}
