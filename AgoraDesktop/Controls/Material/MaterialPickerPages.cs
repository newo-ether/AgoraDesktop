using System;
using Avalonia.Controls;

namespace AgoraDesktop;

internal sealed class MaterialPickerPages : Grid
{
    private readonly bool reduced;
    private readonly MaterialPageFade fade;

    public MaterialPickerPages(bool reduced)
    {
        this.reduced = reduced;
        ClipToBounds = true;
        fade = new MaterialPageFade(this);
        DetachedFromVisualTree += (_, _) => Finish();
    }

    public void Show(Control page, Action<double>? onFrame = null)
    {
        Finish();
        if (reduced || Children.Count == 0)
        {
            Children.Clear();
            Children.Add(page);
            onFrame?.Invoke(1);
            return;
        }
        var old = Children[0];
        Children.Add(page);
        fade.Start(old, page, () => Children.Remove(old), onFrame);
    }

    public void Finish() => fade.Finish();
}
