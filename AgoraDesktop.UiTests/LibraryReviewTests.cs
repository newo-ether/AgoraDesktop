using Agora.Execution.Sync;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Controls.Primitives;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class LibraryReviewTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal async Task VerifyLibraryReviewAsync(bool narrow)
    {
        string shared = narrow ? "团队协作规范" : "Team writing guide";
        string prefix = string.Concat(Enumerable.Repeat("Shared notes\n", 250));
        LibraryOption Version(LibrarySource source, string body) => new(source.ToString(), source,
            new Dictionary<LibraryField, string>
            {
                [LibraryField.Name] = "writing.md",
                [LibraryField.Description] = shared,
                [LibraryField.Content] = prefix + body
            });
        var local = Version(LibrarySource.Local, narrow ? "先说明结论，再补充背景。" : "Start with the conclusion, then add context.");
        var peer = Version(LibrarySource.Peer, narrow ? "先介绍背景，再说明结论。" : "Start with the context, then give the conclusion.");
        var remove = new LibraryOption("delete", LibrarySource.Copy, new Dictionary<LibraryField, string>());
        var review = new LibraryReview("item", "token", 0, 3, [local, peer, remove]);
        var dialog = new LibraryReviewDialog(review, 2, UiText.Get("Skills"), "Android · AB12", false, false) { ZIndex = 200 };
        var shell = Find<Grid>("Shell");
        shell.Children.Add(dialog);
        try
        {
            await UntilAsync(() => Lookup<Border>("LibraryCard1") is { Bounds.Width: > 200 }, "Library comparison rendered");
            var card = Find<Border>("LibraryCard1");
            await UntilAsync(() => narrow ? Grid.GetRow(card) == 1 : Grid.GetColumn(card) == 1, "Responsive card placement");
            await UntilAsync(() => dialog.Surface.Opacity > .99, "Review opened");
            async Task Settled(string operation)
            {
                Check(dialog.IsTransitioning, operation + " starts a transition");
                await UntilAsync(() => !dialog.IsTransitioning, operation + " settles");
                window.UpdateLayout();
                Check(!dialog.GetVisualDescendants().OfType<TransitionPicture>().Any(), "Outgoing view released");
            }
            Check(!Find<Button>("ApplyLibrary").IsEnabled, "No implicit version choice");
            Find<RadioButton>("LibraryVersion1").IsChecked = true;
            await Settled("Select named copy");
            Check(!Find<TextBox>("LibraryRename").IsVisible, "Rename starts collapsed");
            await Snapshot("library-compare");
            double originalHeight = dialog.Surface.Bounds.Height;
            var heights = new List<double>();
            dialog.Surface.SizeChanged += (_, e) => heights.Add(e.NewSize.Height);
            Click("RenameLibrary");
            await Settled("Expand rename");
            if (!narrow)
                Check(heights.Any(h => h > originalHeight && h < dialog.Surface.Bounds.Height),
                    "Rename animates through intermediate heights");
            Check(!Find<Button>("RenameLibrary").IsVisible && Find<Button>("CancelLibraryRename").IsVisible &&
                (narrow || dialog.Surface.Bounds.Height > originalHeight), "Rename expands the surface and offers a close icon");
            Click("CancelLibraryRename");
            await Settled("Collapse rename");
            Check(Math.Abs(dialog.Surface.Bounds.Height - originalHeight) <= 1, "Returning to the original height");
            Click("RenameLibrary");
            await Settled("Reopen rename");
            var name = Find<TextBox>("LibraryRename");
            name.Text = "NUL.md";
            await UntilAsync(() => !Find<Button>("ApplyLibrary").IsEnabled, "Invalid rename disables save");
            name.Text = "guide.md";
            await UntilAsync(() => Find<Button>("ApplyLibrary").IsEnabled, "Valid rename enables save");
            if (narrow)
                Check(((TextBlock)Find<Button>("PreviewLibrary1").Content!).Text == "预览", "Text preview has the correct translation");
            await UntilAsync(() => !dialog.IsTransitioning, "Rename validation settled");
            await Snapshot("library-rename");
            Click("PreviewLibrary1");
            await Settled("Preview");
            await UntilAsync(() => Lookup<Button>("LibraryNext") is { IsEnabled: true }, "Large preview has pages");
            Click("LibraryNext");
            await Settled("Next preview page");
            await Snapshot("library-preview");
            Click("BackLibrary");
            Click("RemoveLibrary");
            Click("ConfirmLibraryRemoval");
            Check(dialog.Choice == null && !dialog.Completion.IsCompleted, "Rapid second click cannot commit deletion");
            await Settled("Immediate back and delete");
            await Snapshot("library-remove");
            Check(Lookup<Button>("ConfirmLibraryRemoval") != null && dialog.Choice == null, "Removal needs confirmation");
            Click("BackLibrary");
            await Settled("Back from confirmation");
            Check(name.Text == "guide.md" && dialog.Choice == null, "Back keeps the draft only");
            Click("ApplyLibrary");
            Check(await dialog.Completion.WaitAsync(Limit) == "save" && dialog.Choice == peer &&
                dialog.Rename == "guide.md", "Save returns the exact reviewed candidate and rename");
        }
        finally { shell.Children.Remove(dialog); }

        var prompt = new LibraryOption("local", LibrarySource.Local, new Dictionary<LibraryField, string>
        {
            [LibraryField.Name] = "aa", [LibraryField.System] = "AAaaajj",
            [LibraryField.User] = "{{prompt}}", [LibraryField.Assistant] = "{{prompt}}"
        });
        var one = new LibraryReviewDialog(new LibraryReview("item", "token", 0, 1, [prompt, remove]),
            1, UiText.Get("System Prompts"), "Android · AB12", true, false) { ZIndex = 200 };
        shell.Children.Add(one);
        try
        {
            await UntilAsync(() => Lookup<Border>("LibraryCard0") is { Bounds.Width: > 200 }, "Prompt rendered");
            Check(one.Heading.Text == "aa" && Lookup<RadioButton>("LibraryVersion0") == null &&
                !Find<TextBox>("LibraryRename").IsVisible, "Single prompt needs no radio or input");
            await Snapshot("library-single");
            Click("PreviewLibrary0");
            Check(!one.IsTransitioning && one.Heading.Text == UiText.Get("Preview Version"), "Reduced motion swaps immediately");
            Click("BackLibrary");
            Click("ApplyLibrary");
            Check(await one.Completion.WaitAsync(Limit) == "save" && one.Choice == prompt, "Keep the one version");
        }
        finally { shell.Children.Remove(one); }
    }
}
