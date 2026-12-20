using System.Text.RegularExpressions;

namespace Agora.Execution;

/// <summary>
/// Raw request framing and image costs before the request safety margin. Keep in sync with
/// Agora's provider/cloud api/util/tokens ContextCostModels, FamilyEnvelopeCosts and pixel rules.
/// </summary>
public sealed record ModelTokenCosts
{
    private static readonly ModelTokenCosts Default = new(Proxy);
    private readonly Func<int, int, long> imageCost;
    private const string ProxyRule = "unpublished-32px-patch-proxy";
    private readonly string imageRule;

    private ModelTokenCosts(Func<int, int, long> imageCost, int perMessage = 8,
        int requestOverhead = 0, int toolSetOverhead = 0, string imageRule = ProxyRule)
    {
        this.imageCost = imageCost;
        this.imageRule = imageRule;
        PerMessage = perMessage;
        RequestOverhead = requestOverhead;
        ToolSetOverhead = toolSetOverhead;
    }

    public int PerMessage { get; }
    public int PerToolDefinition => 16;
    public int PerToolCall => 16;
    public int RequestOverhead { get; }
    public int ToolSetOverhead { get; }

    public static ModelTokenCosts For(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName)) return Default;
        string model = modelName.Trim().ToLowerInvariant();
        int colon = model.IndexOf(':');
        if (colon >= 0)
        {
            if (model[..colon] == "local") return Default;
            model = model[(colon + 1)..];
        }
        // The wire model takes priority over the vendor path and the configured transport.
        string[] components = model.Split('/');
        string name = components[^1].Trim();
        if (name.StartsWith("claude", StringComparison.Ordinal)) return Claude(name);
        if (name.StartsWith("gemini", StringComparison.Ordinal))
        {
            if (Regex.IsMatch(name, @"^gemini-[34](?:[.-]|$)")) return new((_, _) => 1120, imageRule: "gemini-3-4-unspecified-image-1120");
            if (Regex.IsMatch(name, @"^gemini-[12](?:[.-]|$)")) return new(GeminiCrops, imageRule: "gemini-pre3-unspecified-rough-crops");
            return Default;
        }
        if (name.StartsWith("deepseek", StringComparison.Ordinal))
            return name is "deepseek-flash" or "deepseek-v4-flash-vision-exp" ? new(DeepSeek, imageRule: "deepseek-v41-auto-calculator-24c3fb4b") : Default;
        if (name.StartsWith("gpt-", StringComparison.Ordinal) ||
            name.StartsWith("chatgpt", StringComparison.Ordinal) || Regex.IsMatch(name, @"^o[134](?:$|[-.])"))
            return OpenAi(name);

        var vendors = components.AsSpan(0, components.Length - 1);
        if (vendors.Contains("anthropic")) return Claude(name);
        if (vendors.Contains("deepseek")) return Default;
        return vendors.Contains("openai") ? OpenAi(name) : Default;
    }

    public int Image(int? width, int? height)
    {
        // Missing dimensions reserve a provisional cost, irrespective of model and encoded length.
        if (width is not > 0 || height is not > 0) return 1024;
        return (int)Math.Min(int.MaxValue, imageCost(width.Value, height.Value));
    }

    internal ContextImageEstimate ImageEstimate(int? width, int? height, bool unavailable = false) =>
        width is > 0 && height is > 0
            ? new(Image(width, height), imageRule == ProxyRule ? ImageEstimateBasis.Heuristic : ImageEstimateBasis.Documented,
                imageRule, unavailable)
            : new(Image(null, null), ImageEstimateBasis.MissingDimensions, "missing-dimensions-reservation", unavailable);

    private static long Blocks(int edge, int block) => (edge + (long)block - 1) / block;

    private static long Proxy(int width, int height) => Blocks(width, 32) * Blocks(height, 32);

    private static ModelTokenCosts Claude(string name)
    {
        var version = Regex.Match(name, @"(?<![0-9])([0-9]{1,2})[-.]([0-9]{1,2})(?![0-9])");
        if (!version.Success) version = Regex.Match(name, @"(?<![0-9.])([0-9]{1,2})(?![0-9.])");
        if (!version.Success) return new(Proxy, toolSetOverhead: 675);
        int major = int.Parse(version.Groups[1].Value);
        int minor = version.Groups[2].Success ? int.Parse(version.Groups[2].Value) : 0;
        int code = major * 10 + minor;
        // Anthropic auto/none tool-use preamble, charged once for a nonempty tool set.
        int overhead = name.Contains("opus") ? code switch
        {
            55 or 50 => 286, 48 => 290, 46 => 497, 45 => 496, 40 or 41 => 313, _ => 675
        } : name.Contains("sonnet") ? code switch
        {
            50 => 354, 46 => 497, 45 => 496, 40 => 313, _ => 675
        } : name.Contains("haiku") ? code switch
        {
            45 => 496, 35 => 264, _ => 675
        } : 675;
        bool highResolution = major > 4 || major == 4 && minor >= 7;
        return highResolution
            ? new((w, h) => ClaudePatches(w, h, 2576, 4784), toolSetOverhead: overhead,
                imageRule: "claude-high_resolution-automatic-28px-patch")
            : new((w, h) => ClaudePatches(w, h, 1568, 1568), toolSetOverhead: overhead,
                imageRule: "claude-standard-automatic-28px-patch");
    }

    // Anthropic automatic sizing fits the padded edge and the patch count simultaneously.
    private static long ClaudePatches(int width, int height, int maxEdge, int budget)
    {
        int longest = Math.Max(width, height);
        int shortest = Math.Min(width, height);
        long Patches(int edge)
        {
            int other = Math.Max(1, (int)Math.Round((double)edge * shortest / longest, MidpointRounding.ToEven));
            return Blocks(edge, 28) * Blocks(other, 28);
        }
        // Both limits are multiples of the patch edge, so no padded edge can exceed maxEdge.
        int low = 1, high = Math.Min(longest, maxEdge);
        while (low < high)
        {
            int mid = low + (high - low + 1) / 2;
            if (Patches(mid) <= budget) low = mid;
            else high = mid - 1;
        }
        return Patches(low);
    }

    private static ModelTokenCosts OpenAi(string name)
    {
        // Only exact names and dated snapshots inherit a sizing rule.
        string id = Regex.Replace(name, @"-[0-9]{4}-[0-9]{2}-[0-9]{2}$", "");
        static ModelTokenCosts Price(Func<int, int, long> cost, string rule) =>
            new(cost, perMessage: 3, requestOverhead: 3, imageRule: rule);
        return id switch
        {
            "gpt-6-astra" or "gpt-5.6-sol" or "gpt-5.6-terra" or "gpt-5.6-luna"
                => Price((w, h) => OpenAiPatches(w, h, 65535, null, 1.2), "openai-original-auto-65535-30000-reject"),
            "gpt-5.5" => Price((w, h) => OpenAiPatches(w, h, 6000, 10000, 1.2), "openai-5.5-original-auto"),
            "gpt-5.4" or "gpt-5.4-mini" or "gpt-5.4-nano" => Price((w, h) => OpenAiPatches(w, h, 2048, 2500, 1.2), "openai-5.4-high-auto"),
            "gpt-5.2" => Price((w, h) => OpenAiPatches(w, h, 2048, 6144, 1.2), "openai-5.2-auto"),
            "gpt-4.1-mini" => Price((w, h) => OpenAiPatches(w, h, 2048, 6144, 1.62), "openai-4.1-mini-auto"),
            "gpt-4o-mini" => Price((w, h) => OpenAiTiles(w, h, 2833, 5667), "openai-4o-mini-auto"),
            "gpt-4o" or "gpt-4.1" => Price((w, h) => OpenAiTiles(w, h, 85, 170), "openai-4o-4.1-auto"),
            "gpt-5.1" or "gpt-5" => Price((w, h) => OpenAiTiles(w, h, 70, 140), "openai-5-5.1-auto"),
            "o1" or "o1-pro" or "o3" => Price((w, h) => OpenAiTiles(w, h, 75, 150), "openai-o1-o3-auto"),
            _ => Price(Proxy, ProxyRule)
        };
    }

    private static (int Long, int Short) FitEdges(int width, int height, int limit)
    {
        int longest = Math.Max(width, height);
        int shortest = Math.Min(width, height);
        if (longest <= limit) return (longest, shortest);
        int fitted = (int)Math.Round((double)shortest * limit / longest, MidpointRounding.AwayFromZero);
        return (limit, Math.Max(1, fitted));
    }

    private static long OpenAiPatches(int width, int height, int limit, int? budget, double multiplier)
    {
        var (a, b) = FitEdges(width, height, limit);
        long patches = Proxy(a, b);
        if (budget.HasValue && patches > budget.Value)
        {
            double byArea = Math.Sqrt(1024.0 * budget.Value / ((double)a * b));
            double x = a * byArea / 32, y = b * byArea / 32;
            double scale = byArea * Math.Min(Math.Floor(x) / x, Math.Floor(y) / y);
            patches = Proxy(Math.Max(1, (int)(a * scale)), Math.Max(1, (int)(b * scale)));
        }
        return (long)Math.Ceiling(patches * multiplier);
    }

    private static long OpenAiTiles(int width, int height, int baseCost, int tileCost)
    {
        var (a, b) = FitEdges(width, height, 2048);
        if (b > 768)
        {
            a = (int)(a * (768.0 / b));
            b = 768;
        }
        return baseCost + Blocks(a, 512) * Blocks(b, 512) * tileCost;
    }

    private static long GeminiCrops(int width, int height)
    {
        if (width <= 384 && height <= 384) return 258;
        int crop = Math.Max(1, (int)(Math.Min(width, height) / 1.5));
        return Blocks(width, crop) * Blocks(height, crop) * 258;
    }

    // DeepSeek v4.1 auto calculator. Row separators make orientation significant.
    private static long DeepSeek(int width, int height)
    {
        const int patch = 14, cell = 3 * patch, budget = 1024;
        static long Cost(int w, int h) => Blocks(h, cell) * (Blocks(w, cell) + 1) + 2;
        for (int step = 0; step < 10; step++)
        {
            var previous = (width, height);
            double area = (double)width * height;
            double scale = area < 295936 ? Math.Sqrt(295936 / area) : 1.0;
            width = Math.Max(1, (int)(width * scale));
            height = Math.Max(1, (int)(height * scale));
            if (Cost(width, height) <= budget)
            {
                width = (int)Blocks(width, patch) * patch;
                height = (int)Blocks(height, patch) * patch;
            }
            else
            {
                double aspect = (double)height / width;
                double columns = Math.Sqrt((budget - 2) / aspect + 0.25) - 0.5;
                double rows = columns * aspect;
                if (columns < 1) (width, height) = (cell, (budget - 2) / 2 * cell);
                else if (rows < 1) (width, height) = ((budget - 3) * cell, cell);
                else
                {
                    scale = Math.Min((int)columns * (double)cell / width, (int)rows * (double)cell / height);
                    width = (int)(width * scale / patch) * patch;
                    height = (int)(height * scale / patch) * patch;
                }
            }
            if (previous == (width, height)) return Cost(width, height);
        }
        // Extreme aspect ratios can cycle between the minimum area and maximum cost.
        return budget;
    }
}
