using System.Text.Json;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class ToolDetailsTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    // Seed a completed historical tool with a synthetic image, entirely in this window's own store.
    internal static void SeedImageTool(DesktopDataPaths paths)
    {
        var dir = Directory.CreateDirectory(Path.Combine(paths.Root, "media"));
        string path = Path.Combine(dir.FullName, "preview.png");
        using (var art = new RenderTargetBitmap(new PixelSize(360, 240)))
        {
            using (var canvas = art.CreateDrawingContext())
            {
                canvas.FillRectangle(Brushes.SteelBlue, new Rect(0, 0, 360, 240));
                canvas.DrawEllipse(Brushes.Gold, null, new Point(180, 120), 80, 80);
            }
            art.Save(path, PngBitmapEncoderOptions.Default);
        }
        var tool = new
        {
            type = "tool", toolName = "image_generate", toolCallId = "image1", toolState = "succeeded",
            toolArgs = """{"prompt":"Yellow circle on blue"}""", toolResult = "Generated.",
            toolImages = new object[] { new { }, new { path, width = 360, height = 240 }, new { unavailable = true } }
        };
        var payload = JsonSerializer.Serialize(new
        {
            text = "Here is your image.",
            segments = new object[] { tool, new { type = "text", content = "Here is your image." } }
        });
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.Database, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO conversations(id,title,last_updated,data_changed_at,unread,payload)
            VALUES('art','Test image',2,2,0,'{}');
            INSERT INTO runs VALUES('draw','art',NULL,2,0,1,2,NULL,2,0,NULL,'{}');
            INSERT INTO messages VALUES('request','art',NULL,'draw',0,NULL,0,4,1,NULL,'{"text":"Draw a yellow circle."}');
            INSERT INTO messages VALUES('picture','art','request','draw',1,NULL,1,4,2,$model,$payload);
            """;
        cmd.Parameters.AddWithValue("$model", Model);
        cmd.Parameters.AddWithValue("$payload", payload);
        cmd.ExecuteNonQuery();
    }

    internal async Task ImageToolAsync(bool narrow)
    {
        if (narrow) Click("DrawerToggle");
        Button? Row() => window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "ConversationRow" && b.Tag is "art");
        await UntilAsync(() => Row() is { IsEffectivelyVisible: true }, "image conversation");
        Row()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        string target = narrow ? "ToolDetail" : "ThinkingGroup";
        await UntilAsync(() => Lookup<Border>("UserBubble")?.Tag is "request" &&
            Lookup<Button>(target) is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true }, "image tool card");
        Check(Lookup<Control>("UserAttachments") == null && Lookup<Control>("ToolImage") == null,
            "no extra attachment row in the assistant message");
        Click(target);
        if (!narrow)
        {
            await UntilAsync(() => Lookup<Button>("DetailListItem") != null, "image group opened");
            Click("DetailListItem");
        }
        await UntilAsync(() => Lookup<Button>("ToolImage") is { IsHitTestVisible: true }, "loaded in-sheet tool image");
        var buttons = Find<StackPanel>("ToolDetailImages").GetVisualDescendants().OfType<Button>().Where(b => b.Name == "ToolImage").ToArray();
        Check(buttons.Length == 2 && !buttons[1].IsHitTestVisible, "missing artifact disabled without losing image indices");
        Check(buttons[1].Bounds.Height > 0 && buttons[1].Bounds.Size == buttons[0].Bounds.Size,
            "missing generated image preserves the same square as the loaded preview");
        Check(buttons[0].Bounds.Width > 150 && Math.Abs(buttons[0].Bounds.Width - buttons[0].Bounds.Height) < 1,
            "generated image uses a full-width square");
        Check(Lookup<Control>("UserAttachments") == null, "sheet uses tool media instead of user attachment strip");
        if (Environment.GetEnvironmentVariable("AGORA_UI_SCREENSHOTS") is { Length: > 0 } directory)
        {
            await Task.Delay(550);
            Directory.CreateDirectory(directory);
            using var snapshot = new RenderTargetBitmap(PixelSize.FromSize(window.Bounds.Size, 1));
            snapshot.Render(window);
            snapshot.Save(Path.Combine(directory, $"image-tool-{window.Width}.png"), PngBitmapEncoderOptions.Default);
        }
        Click("ToolImage");
        await UntilAsync(() => Lookup<Control>("AttachmentViewer") != null, "tool image viewer opened");
        Click("CloseAttachmentViewer");
        await UntilAsync(() => Lookup<Control>("AttachmentViewer") == null, "returned from image viewer");
        await CloseDetailsAsync();
    }
}
