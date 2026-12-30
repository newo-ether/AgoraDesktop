using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed record ChatModelChoice(DesktopModelReference Reference, string Label);
public sealed record ChatModelState(IReadOnlyList<ChatModelChoice> Choices, ChatModelChoice? Selected,
    OpenAiChatConfiguration? Configuration);
