using System.Collections.Generic;

namespace AgoraDesktop;

// Preview-only values. These records are not runtime messages or durable conversation data.
internal sealed record PreviewMessage(bool IsUser, string Text, string? Heading = null,
    string? Code = null, string? Thought = null, string? Tool = null);
internal sealed record PreviewConversation(string Id, string Title, IReadOnlyList<PreviewMessage> Messages);

internal static class PreviewFixtures
{
    public static IReadOnlyList<PreviewConversation> Conversations { get; } =
        new List<PreviewConversation>
        {
            new("review", "Demo: Design review", new List<PreviewMessage>
            {
                new(true, "Review these notes for a small command-line renderer. What should we verify before sharing a build?"),
                new(false,
                    "Start with the path a person will use most often. A correct image is only part of a reliable render.\n\n" +
                    "1. Render a tiny scene with a known camera and output size.\n" +
                    "2. Cancel a longer job and confirm that no worker remains.\n" +
                    "3. Open a scene whose texture is missing and check the error.\n\n" +
                    "Keep the scene, command and expected result together so the check can be repeated.",
                    Heading: "A focused release check",
                    Code: "renderer --scene samples/studio.scene\n         --width 1280 --height 720\n         --output preview.png",
                    Thought: "Thinking / Check the ordinary path, cancellation, and a useful failure.",
                    Tool: "Tool preview / inspect_scene / samples/studio.scene"),
                new(true, "Add a note about comparing results across machines."),
                new(false, "Record the renderer version, device and color configuration with each image. Compare the same scene and seed; separate expected floating-point differences from missing geometry or textures.")
            }.AsReadOnly()),
            new("walk", "Demo: A quiet weekend walk", new List<PreviewMessage>
            {
                new(true, "Sketch a relaxed two-hour walk, with time to stop and draw."),
                new(false, "Choose a short loop rather than a distant destination.\n\n" +
                    "- First 30 minutes: walk toward a park or waterfront.\n" +
                    "- Next 40 minutes: sit somewhere shaded and sketch one subject.\n" +
                    "- Final 50 minutes: take a different route back, with a cafe stop.\n\n" +
                    "Leave enough time that you can stop without watching the clock.", Heading: "Leave room to pause")
            }.AsReadOnly()),
            new("long", "Demo: A deliberately long conversation title for checking the available space", new List<PreviewMessage>
            {
                new(true, "A"),
                new(false, "A long identifier should stay inspectable without widening the conversation. Ordinary prose should wrap inside the available message width.",
                    Heading: "Small details",
                    Code: "output/artifacts/renderer/reference-scenes/studio/linear/preview-with-a-deliberately-long-file-name.exr\n\n{\n  \"width\": 1280,\n  \"height\": 720,\n  \"colorSpace\": \"linear\"\n}")
            }.AsReadOnly())
        }.AsReadOnly();
}
