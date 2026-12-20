using System;

namespace AgoraDesktop;

public sealed partial class MarkdownView
{
    internal bool AllowHtmlPreview { get; init; }
    private bool _htmlSearchActive;
    internal bool HtmlSearchActive
    {
        get => _htmlSearchActive;
        set
        {
            if (_htmlSearchActive == value) return;
            _htmlSearchActive = value;
            RefreshHtmlCards();
        }
    }

    internal event Action? HtmlChanged;
    private void RefreshHtmlCards() => HtmlChanged?.Invoke();
}
