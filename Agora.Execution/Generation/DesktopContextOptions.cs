namespace Agora.Execution;

public sealed record DesktopContextOptions(int Window = 262144, bool Visualize = false, bool CompactEnabled = true,
    int ThresholdPercent = 90, int RetainCount = DesktopContextOptions.DefaultRetainCount, bool PreserveSystemPrompt = true, string? Model = null,
    string Prompt = CompactDefaults.Prompt)
{
    public const int DefaultRetainCount = 0;
}
