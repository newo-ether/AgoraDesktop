using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace AgoraDesktop;

internal static class DesktopImageImporter
{
    public static Task<PreparedDraftImage> PrepareAsync(string source,string directory,CancellationToken token) => Task.Run(()=>
    {
        token.ThrowIfCancellationRequested();
        using var stream=File.OpenRead(source);
        using var codec=SKCodec.Create(stream) ?? throw new InvalidDataException("Unsupported image.");
        int width=codec.Info.Width,height=codec.Info.Height;
        if(width<=0||height<=0||(long)width*height>100_000_000) throw new InvalidDataException("Image dimensions exceed the import limit.");
        int targetWidth=Math.Max(1,(int)Math.Round(width*Math.Min(1,1536d/Math.Max(width,height))));
        stream.Position=0;
        using var image=Bitmap.DecodeToWidth(stream,targetWidth);
        token.ThrowIfCancellationRequested();
        string path=Path.Combine(directory,"ready.png");
        using(var output=new FileStream(path,FileMode.Create,FileAccess.Write,FileShare.None))
        { image.Save(output,PngBitmapEncoderOptions.Default); output.Flush(flushToDisk:true); }
        return new PreparedDraftImage(path,Path.GetFileName(source),image.PixelSize.Width,image.PixelSize.Height);
    },token);
}
