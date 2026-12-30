using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Agora.Storage;
using Avalonia.Controls;
using Avalonia.VisualTree;
using SkiaSharp;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class HtmlImageTests
{
    public static async Task CheckPreviewImagesAsync()
    {
        var folder = Directory.CreateTempSubdirectory("agora-preview-");
        try
        {
            string root = folder.CreateSubdirectory("media").FullName;
            using var bitmap = new SKBitmap(2, 2);
            bitmap.Erase(SKColors.Red);
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            var bytes = encoded.ToArray();
            string pixel = Path.Combine(root, "red pixel.png"), invalid = Path.Combine(root, "invalid.png");
            string outside = Path.Combine(folder.FullName, "outside.png");
            File.WriteAllBytes(pixel, bytes);
            File.WriteAllBytes(outside, bytes);
            File.WriteAllText(invalid, "<svg/>");
            static StoredMessage Row(object value) => new("u", "c", null, "r", 0, StoredMessageRole.User,
                StoredMessageStatus.Success, 1, payload: new JsonObjectPayload(JsonSerializer.Serialize(value)));
            static string Url(string path) => "shell://" + Uri.EscapeDataString(Agora.Execution.LocalShellTools.ServerName) + "/" + path.TrimStart('/').Replace('\\', '/').Replace(" ", "%20");
            string src = Url(pixel);
            var user = Row(new { images = new[] { pixel, outside, invalid }, attachmentMeta = "[]" });
            var images = new HtmlImageSet(root, () => [user]);
            string tag = $"<img id='pixel' src='{src}'>";
            var skip = $"<!--{tag}--><style>{tag}</style><script>{tag}</script><title>{tag}</title>" +
                $"<textarea>{tag}</textarea><img alt='{src}'><img src={src}><img src='missing' src='{src}'>";
            Check(HtmlImageSet.Rewrite(skip, _ => "unexpected") == skip, "Only explicit quoted image sources are mapped");
            string source = tag + $"<IMG SRC = \"{src}\"><img src='{Url(outside)}'><img src='{Url(invalid)}'>" +
                $"<img src='{Url(Path.Combine(root, "other.png"))}'>";
            using var resources = new HtmlPreviewResources(source, "#fff", "#000", images: images);
            static string[] Tokens(HtmlPreviewResources value) =>
                Regex.Matches(Encoding.UTF8.GetString(value.Document(false).Bytes), Regex.Escape(value.Root) + "image/[a-f0-9]{32}")
                    .Select(match => match.Value).ToArray();
            var urls = Tokens(resources);
            Check(urls.Length == 4 && urls[0] == urls[1], "Preview tokens are scoped to known attachments and reused");
            var image = await resources.ImageAsync(urls[0], default);
            Check(image != null && image.Bytes.SequenceEqual(bytes) && image.Headers.Contains("image/png") &&
                !image.Headers.Contains("Access-Control"), "Local pixels are served without a CORS grant");
            Check(await resources.ImageAsync(urls[2], default) == null && await resources.ImageAsync(urls[3], default) == null,
                "Out-of-root and disguised non-image attachments are refused");
            var files = Enumerable.Range(0, 17).Select(i => Path.Combine(root, $"{i}.png")).ToArray();
            var asFile = Row(new { attachmentMeta = JsonSerializer.Serialize(new
            {
                items = files.Select(file => new { type = "image", storage = "app_private", originalUri = file })
            }) });
            using var other = new HtmlPreviewResources(string.Concat(files.Select(file => $"<img src='{Url(file)}'>")),
                "#fff", "#000", images: new HtmlImageSet(root, () => [asFile]));
            Check(Tokens(other).Length == 16 && await other.ImageAsync(urls[0], default) == null,
                "The image limit applies to As File copies and another card cannot reuse tokens");
            var page = new HtmlPreviewPage();
            var answer = new StoredMessage("answer", "c", "u", "r", 1, StoredMessageRole.Model,
                StoredMessageStatus.Success, 2, payload: JsonObjectPayload.Empty);
            page.Publish([user, answer]);
            var original = page.Bind(root, answer);
            using var mounted = new HtmlPreviewResources(tag, "#fff", "#000", images: original);
            string granted = Tokens(mounted).Single();
            page.Publish([user, answer]);
            Check(await mounted.ImageAsync(granted, default) != null,
                "remeasuring an attached message preserves its existing image grant");
            var replaced = new StoredMessage("answer", "c", "other", "r2", 1, StoredMessageRole.Model,
                StoredMessageStatus.Success, 2, payload: JsonObjectPayload.Empty);
            page.Publish([user, replaced]);
            Check(original.Allowed().Count == 0 && await Task.Run(() => mounted.ImageAsync(granted, default)) == null,
                "reused message ID on another branch has no old preview prefix or URL");
            original.Retire();
            page.Publish([user, answer]);
            var reopened = page.Bind(root, answer);
            using var fresh = new HtmlPreviewResources(tag, "#fff", "#000", images: reopened);
            Check(await Task.Run(() => mounted.ImageAsync(granted, default)) == null &&
                await fresh.ImageAsync(Tokens(fresh).Single(), default) != null,
                "returning to the same ID cannot revive a retired preview URL");
            page.Publish([answer, user]);
            Check(reopened.Allowed().Count == 0, "a later attachment cannot enter an earlier preview");
            resources.Dispose();
            Check(await resources.ImageAsync(urls[0], default) == null, "Closing the card retires its image tokens");
            await CheckPreviewPixelsAsync(images, tag);
        }
        finally { folder.Delete(true); }
    }

    private static async Task CheckPreviewPixelsAsync(HtmlImageSet images, string tag)
    {
        var view = new MarkdownView { AllowHtmlPreview = true, HtmlImages = images };
        var window = new Window { Width = 440, Height = 550, ShowInTaskbar = false, Content = new ScrollViewer { Content = view } };
        window.Show();
        window.Activate();
        try
        {
            view.Update("~~~html-preview\n" + tag + "\n~~~");
            await view.RenderCompletion;
            window.UpdateLayout();
            var canvas = view.GetVisualDescendants().OfType<HtmlCanvas>().Single();
            long start = Environment.TickCount64;
            while (!canvas.Ready && canvas.Failure == null && Environment.TickCount64 - start < 24000)
                await Task.Delay(20);
            Check(canvas.Ready && await canvas.EvaluateFixtureAsync("document.images[0].naturalWidth") == "2",
                "WebView displays the managed image");
            Check(await canvas.EvaluateFixtureAsync("""
                (()=>{const ctx=document.createElement('canvas').getContext('2d');
                ctx.drawImage(document.images[0],0,0);
                try {ctx.getImageData(0,0,1,1);return false} catch(e){return e.name==='SecurityError'}})()
                """) == "true", "Generated scripts cannot read local pixels");
        }
        finally { window.Close(); }
    }
}
