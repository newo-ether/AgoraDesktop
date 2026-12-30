using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Animation;
using Avalonia.Media.Imaging;

namespace AgoraDesktop;

// Decode off the UI thread; detached/replaced occurrences never publish stale bitmaps.
internal sealed class AttachmentPreviewImage : Grid
{
    // Image normally arranges to zero without a source. The parent already
    // reserved the viewport, so keep it through loading, failure and retry.
    private sealed class PreviewImage : Image
    {
        protected override Size ArrangeOverride(Size finalSize) =>
            Source is null ? finalSize : base.ArrangeOverride(finalSize);
    }

    private readonly string _path, _root;
    private readonly Func<CancellationToken, Task<string?>>? _snapshot;
    public string? LoadedPath => IsImageLoaded ? _loadedPath : null;
    private string? _loadedPath;
    private readonly bool _full, _managed, _toolPreview;
    private readonly Image _image;
    private readonly Control _status;
    private Bitmap? _bitmap;
    private CancellationTokenSource? _load;
    public bool IsImageLoaded { get; private set; }
    public bool Failed { get; private set; }
    public event Action<bool>? Completed;
    internal const string ImageGeometry = "M21 19 V5 C21 3.9 20.1 3 19 3 H5 C3.9 3 3 3.9 3 5 V19 C3 20.1 3.9 21 5 21 H19 C20.1 21 21 20.1 21 19 z M8.9 13.98 L11 16.51 L14.1 12.52 C14.3 12.26 14.7 12.26 14.9 12.53 L18.41 17.21 C18.66 17.54 18.42 18.01 18.01 18.01 H6.02 C5.6 18.01 5.37 17.53 5.63 17.2 L8.12 14 C8.31 13.74 8.69 13.73 8.9 13.98 z";
    private const string BrokenGeometry = "M21 5 V11.59 L18.71 9.29 C18.32 8.9 17.68 8.9 17.29 9.29 L14 12.59 L10.71 9.3 C10.32 8.91 9.69 8.91 9.3 9.3 L6 12.59 L3 9.58 L3 5 C3 3.9 3.9 3 5 3 H19 C20.1 3 21 3.9 21 5 z M18 11.42 L21 14.43 L21 19 C21 20.1 20.1 21 19 21 L5 21 C3.9 21 3 20.1 3 19 V12.42 L5.29 14.71 C5.68 15.1 6.31 15.1 6.7 14.71 L10 11.41 L13.29 14.7 C13.68 15.09 14.31 15.09 14.7 14.7 L18 11.42 z";

    public AttachmentPreviewImage(string path, string root, bool full, bool reduced = false, bool managedPresentation = false,
        bool toolPreview = false, bool squareCrop = false, Func<CancellationToken, Task<string?>>? snapshot = null)
    {
        _path = path; _root = root; _full = full; _managed = managedPresentation; _toolPreview = toolPreview;
        _snapshot = snapshot;
        ClipToBounds = true;
        _image = toolPreview ? new PreviewImage() : new Image();
        _image.Name = full ? "AttachmentFullImage" : "AttachmentThumbnailImage";
        _image.Stretch = full || (toolPreview && !squareCrop) ? Stretch.Uniform : Stretch.UniformToFill;
        _image.Opacity = 0;
        if (!reduced && !_managed) _image.Transitions = [new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(200) }];
        Children.Add(_image);
        _status = full ? new MaterialCircularProgress(18, 3, reduced) { Foreground = Brushes.White } :
            toolPreview ? new MaterialCircularProgress(28, 3, reduced) :
            new MaterialIcon { Data = StreamGeometry.Parse(ImageGeometry), Width = 24, Height = 24 };
        if (toolPreview) _status.Bind(MaterialCircularProgress.ForegroundProperty, this.GetResourceObservable("Primary"));
        if (snapshot != null && !reduced)
            _status.Transitions = [new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(200) }];
        _status.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
        _status.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        SetStatusVisible(!managedPresentation);
        Children.Add(_status);
        AttachedToVisualTree += async (_, _) => await LoadAsync();
        DetachedFromVisualTree += (_, _) =>
        {
            var previous = _load;
            _load = null;
            previous?.Cancel();
            _image.Source = null;
            _bitmap?.Dispose();
            _bitmap = null;
            _loadedPath = null;
            IsImageLoaded = false;
            SetStatusVisible(false);
        };
    }

    private void SetStatusVisible(bool visible)
    {
        if (_snapshot == null) _status.IsVisible = visible;
        else _status.Opacity = visible ? 1 : 0;
        if (_status is MaterialCircularProgress progress) progress.IsPaused = !visible;
    }

    private async Task LoadAsync()
    {
        using var request = new CancellationTokenSource();
        _load = request;
        var token = request.Token;
        Failed = false; SetStatusVisible(!_managed);
        for (int i = Children.Count - 1; i >= 2; i--) Children.RemoveAt(i);
        try
        {
            var path = _snapshot == null ? _path : await _snapshot(token);
            if (token.IsCancellationRequested) return;
            if (string.IsNullOrEmpty(path)) throw new System.IO.IOException();
            var bitmap = await Task.Run(() =>
            {
                using var stream = MessageAttachments.OpenOwned(path, _root);
                // Bound both axes. A thin portrait must not be scaled to a
                // 2560px width with an arbitrarily tall allocation.
                int limit = _full ? 2560 : _toolPreview ? 960 : 240;
                using var codec = SkiaSharp.SKCodec.Create(new SkiaSharp.SKManagedStream(stream, false));
                if (codec == null) throw new System.IO.InvalidDataException();
                var info = codec.Info;
                stream.Position = 0;
                if (Math.Max(info.Width, info.Height) <= limit) return new Bitmap(stream);
                return info.Height > info.Width ? Bitmap.DecodeToHeight(stream, limit) : Bitmap.DecodeToWidth(stream, limit);
            }, token);
            if (token.IsCancellationRequested) { bitmap.Dispose(); return; }
            _loadedPath = path;
            _bitmap = bitmap; _image.Source = bitmap; _image.Opacity = 1; SetStatusVisible(false);
            IsImageLoaded = true; Failed = false; Completed?.Invoke(true);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException or NullReferenceException
            or System.Net.Http.HttpRequestException or OperationCanceledException or System.IO.InvalidDataException)
        {
            if (token.IsCancellationRequested) return;
            IsImageLoaded = false; Failed = true; SetStatusVisible(false);
            if (_managed) { Completed?.Invoke(false); return; }
            var icon = new MaterialIcon { Name = "AttachmentFailedIcon", Data = StreamGeometry.Parse(_full || _toolPreview ? BrokenGeometry : ImageGeometry),
                Width = _full || _toolPreview ? 32 : 24, Height = _full || _toolPreview ? 32 : 24,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            if (_full) icon.Foreground = Brushes.White;
            if (_toolPreview) icon.Foreground = Brushes.Gray;
            Children.Add(icon); Completed?.Invoke(false);
        }
        finally
        {
            if (ReferenceEquals(_load, request)) _load = null;
        }
    }
}
