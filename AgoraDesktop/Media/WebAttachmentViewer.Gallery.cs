using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed partial class WebAttachmentViewer
{
    // Keep just the current picture and the adjacent pages mounted. Never
    // detach and re-decode the picture currently visible at the end of a drag.
    private Dictionary<int, Border>? _pages;
    private FrameTimer? _settle;
    private IPointer? _paging;
    private double _startX, _sampleX, _speed, _offset;
    private ulong _sampleAt;

    private void EnablePicturePaging()
    {
        _pages = [];
        _viewport.PointerPressed += (_, e) =>
        {
            if (_closing || _zoom > 1 || _pinchZoom != null || _paging != null || e.ClickCount != 1 ||
                _settle != null || !e.GetCurrentPoint(_viewport).Properties.IsLeftButtonPressed) return;
            _paging = e.Pointer;
            _sampleAt = e.Timestamp;
            _sampleX = _startX = e.GetPosition(_viewport).X;
            _speed = 0;
        };
        _viewport.PointerMoved += (_, e) =>
        {
            if (_paging != e.Pointer) return;
            double x = e.GetPosition(_viewport).X, delta = x - _startX;
            if (_offset == 0 && Math.Abs(delta) <= 4) return;
            if (e.Pointer.Captured != _viewport) e.Pointer.Capture(_viewport);
            if (e.Timestamp > _sampleAt)
            {
                _speed = 1000 * (x - _sampleX) / (e.Timestamp - _sampleAt);
                _sampleAt = e.Timestamp;
                _sampleX = x;
            }
            TranslatePictures(delta);
            e.Handled = true;
        };
        _viewport.PointerReleased += (_, e) =>
        {
            if (_paging != e.Pointer) return;
            _paging = null;
            if (_offset == 0) return;
            double speed = e.Timestamp - _sampleAt <= 100 ? _speed : 0;
            bool page = Math.Abs(_offset) > _viewport.Bounds.Width / 2 || speed * Math.Sign(_offset) > 600;
            SettlePictures(page ? Index - Math.Sign(_offset) : Index, speed);
            e.Handled = true;
        };
        _viewport.PointerCaptureLost += (_, _) => { if (_paging != null) ResetPaging(); };
        _viewport.SizeChanged += (_, _) => ResetPaging();
        DetachedFromVisualTree += (_, _) => ResetPaging();
    }

    private void MountPictures()
    {
        var pages = _pages!;
        foreach (int key in pages.Keys.Where(key => Math.Abs(key - Index) > 1).ToArray())
        {
            _viewport.Children.Remove(pages[key]);
            pages.Remove(key);
        }
        for (int i = Math.Max(0, Index - 1); i <= Math.Min(Index + 1, _items.Length - 1); i++)
        {
            if (!pages.TryGetValue(i, out var page))
            {
                page = new Border
                {
                    ClipToBounds = true, RenderTransform = new TranslateTransform(),
                    Child = new WebAttachmentImage(_items[i].Path, _root, true, _reduced)
                };
                pages.Add(i, page);
                _viewport.Children.Add(page);
            }
            var image = (WebAttachmentImage)page.Child!;
            if (i != Index) { image.RenderTransform = null; continue; }
            _image = image;
            image.RenderTransformOrigin = RelativePoint.Center;
            image.RenderTransform = new TransformGroup { Children = { _scale, _pan } };
        }
        ResetPaging();
    }

    private void ResetPaging()
    {
        _settle?.Stop();
        _settle = null;
        _paging = null;
        if (_pages != null) TranslatePictures(0);
    }

    private void TranslatePictures(double offset)
    {
        double width = _viewport.Bounds.Width;
        _offset = Math.Clamp(offset, Index + 1 < _items.Length ? -width : 0, Index > 0 ? width : 0);
        foreach (var (index, page) in _pages!)
            ((TranslateTransform)page.RenderTransform!).X = (index - Index) * width + _offset;
    }

    private void SettlePictures(int next, double speed)
    {
        if (_reduced) { Navigate(next); return; }
        double target = (Index - next) * _viewport.Bounds.Width;
        double from = _offset - target;
        long started = Environment.TickCount64;
        _settle = new FrameTimer(this, () =>
        {
            // Critically damped Compose pager spring, stiffness 400.
            double t = (Environment.TickCount64 - started) / 1000d;
            double remaining = (from + (speed + 20 * from) * t) * Math.Exp(-20 * t);
            if (t >= .65 || Math.Abs(remaining) < .2 || Math.Sign(from) != Math.Sign(remaining))
                Navigate(next);
            else TranslatePictures(target + remaining);
        });
        _settle.Start();
    }
}
