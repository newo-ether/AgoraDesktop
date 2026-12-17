using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.LogicalTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    private IReadOnlySet<string>? _retainedContextIds;

    private void ApplyContextRollout(IReadOnlySet<string>? retained)
    {
        _retainedContextIds = retained;
        bool enabled = _runtime.ReadContextOptions().Visualize && retained is not null;
        foreach (var (row, entrance) in _messageRows.Values)
        {
            if (entrance.Child is not { } content) continue;
            bool live = row.Status is Agora.Storage.StoredMessageStatus.Transcribing or Agora.Storage.StoredMessageStatus.Sending or Agora.Storage.StoredMessageStatus.Thinking or Agora.Storage.StoredMessageStatus.ToolCalling;
            var targets = row.Role == Agora.Storage.StoredMessageRole.User && !row.Id.StartsWith("compact_", System.StringComparison.Ordinal)
                ? content.GetLogicalDescendants().OfType<Control>().Where(control => control.Name is "UserBubble" or "MessageActionsHost")
                : new[] { content };
            foreach (var target in targets)
            {
                if (ReducedMotion) target.Transitions = null;
                else target.Transitions ??= new Transitions { new DoubleTransition { Property = OpacityProperty,
                    Duration = System.TimeSpan.FromMilliseconds(240), Easing = MotionClock.Standard } };
                target.Opacity = enabled && !live && !retained!.Contains(row.Id) ? .38 : 1;
            }
        }
    }
}
