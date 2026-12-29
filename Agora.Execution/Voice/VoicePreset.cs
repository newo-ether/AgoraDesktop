using System.Linq;

namespace Agora.Execution;

// Matches SpeechCloudPresets.kt and TtsCloudPresets.kt. New endpoints never inherit a saved key.
public sealed record VoicePreset(string Id, string Label, string Protocol, string Url, string? Provider,
    string[] Models, (string Id, string Label)[] Voices, string? DefaultName)
{
    public static IReadOnlyList<VoicePreset> Options(bool output) => Array.AsReadOnly(output ? Synthesis : Recognition);
    public static VoicePreset Lookup(bool output, string id) => Options(output).FirstOrDefault(p => p.Id == id) ?? Options(output)[^1];

    private static readonly VoicePreset[] Recognition =
    [
        new("openai", "OpenAI", "openai", "https://api.openai.com/v1", "OpenAI",
            ["gpt-transcribe", "gpt-4o-transcribe", "gpt-4o-mini-transcribe", "whisper-1"],
            [], null),
        new("gemini", "Google Gemini", "gemini", "https://generativelanguage.googleapis.com/v1beta", "Google",
            ["gemini-3.5-transcribe"],
            [], null),
        new("qwen", "Qwen (DashScope)", "dashscope", "https://dashscope-intl.aliyuncs.com/compatible-mode/v1", "Qwen",
            ["qwen3-asr-flash"],
            [], null),
        new("groq", "Groq", "openai", "https://api.groq.com/openai/v1", "Groq",
            ["whisper-large-v3-turbo", "whisper-large-v3"],
            [], null),
        new("siliconflow", "SiliconFlow", "openai", "https://api.siliconflow.cn/v1", "SiliconFlow",
            ["FunAudioLLM/SenseVoiceSmall", "TeleAI/TeleSpeechASR"],
            [], null),
        new("mistral", "Mistral", "openai", "https://api.mistral.ai/v1", "Mistral",
            ["voxtral-mini-transcribe-3", "voxtral-small-transcribe-3"],
            [], null),
        new("deepseek", "DeepSeek", "deepseek", "https://api.deepseek.com/v1", "DeepSeek",
            ["deepseek-asr"],
            [], "DeepSeek ASR"),
        new("elevenlabs", "ElevenLabs", "elevenlabs", "https://api.elevenlabs.io/v1", null,
            ["scribe_v3", "scribe_v2"],
            [], null),
        new("deepgram", "Deepgram", "deepgram", "https://api.deepgram.com/v1", null,
            ["nova-3"],
            [], null),
        new("custom", "Custom", "openai", "", null,
            [],
            [], null),
    ];

    private static readonly VoicePreset[] Synthesis =
    [
        new("openai", "OpenAI", "openai", "https://api.openai.com/v1", "OpenAI",
            ["gpt-4o-mini-tts", "tts-1", "tts-1-hd"],
            [("marin", "marin"), ("cedar", "cedar"), ("alloy", "alloy"), ("ash", "ash"), ("ballad", "ballad"), ("coral", "coral"), ("echo", "echo"), ("fable", "fable"), ("nova", "nova"), ("onyx", "onyx"), ("sage", "sage"), ("shimmer", "shimmer"), ("verse", "verse")], null),
        new("gemini", "Google Gemini", "gemini", "https://generativelanguage.googleapis.com/v1beta", "Google",
            ["gemini-3.8-flash-tts", "gemini-3.8-flash-lite-tts", "gemini-3.1-flash-tts-preview", "gemini-2.5-pro-preview-tts"],
            [("Kore", "Kore"), ("Puck", "Puck"), ("Zephyr", "Zephyr"), ("Charon", "Charon"), ("Fenrir", "Fenrir"), ("Leda", "Leda"), ("Orus", "Orus"), ("Aoede", "Aoede"), ("Callirrhoe", "Callirrhoe"), ("Autonoe", "Autonoe"), ("Enceladus", "Enceladus"), ("Iapetus", "Iapetus"), ("Umbriel", "Umbriel"), ("Algieba", "Algieba"), ("Despina", "Despina"), ("Erinome", "Erinome"), ("Sulafat", "Sulafat"), ("Achird", "Achird"), ("Vindemiatrix", "Vindemiatrix"), ("Sadachbia", "Sadachbia")], null),
        new("deepseek", "DeepSeek", "deepseek", "https://api.deepseek.com/v1", "DeepSeek",
            ["deepseek-tts"],
            [("stella", "stella"), ("tide", "tide")], "DeepSeek TTS"),
        new("qwen", "Qwen (DashScope)", "dashscope", "https://dashscope-intl.aliyuncs.com/api/v1", "Qwen",
            ["qwen3-tts-flash"],
            [("Cherry", "Cherry"), ("Serena", "Serena"), ("Ethan", "Ethan"), ("Chelsie", "Chelsie"), ("Momo", "Momo"), ("Vivian", "Vivian"), ("Moon", "Moon"), ("Maia", "Maia"), ("Kai", "Kai"), ("Nofish", "Nofish"), ("Bella", "Bella"), ("Jennifer", "Jennifer"), ("Ryan", "Ryan")], null),
        new("elevenlabs", "ElevenLabs", "elevenlabs", "https://api.elevenlabs.io/v1", null,
            ["eleven_flash_v2_5", "eleven_multilingual_v2", "eleven_v4"],
            [("JBFqnCBsd6RMkjVDRZzb", "George"), ("EXAVITQu4vr4xnSDxMaL", "Sarah"), ("21m00Tcm4TlvDq8ikWAM", "Rachel"), ("pNInz6obpgDQGcFmaJgB", "Adam"), ("Xb7hH8MSUJpSbSDYk0k2", "Alice")], null),
        new("siliconflow", "SiliconFlow", "openai", "https://api.siliconflow.cn/v1", "SiliconFlow",
            ["FunAudioLLM/CosyVoice2-0.5B", "fishaudio/fish-speech-1.5"],
            [("FunAudioLLM/CosyVoice2-0.5B:alex", "alex"), ("FunAudioLLM/CosyVoice2-0.5B:anna", "anna"), ("FunAudioLLM/CosyVoice2-0.5B:bella", "bella"), ("FunAudioLLM/CosyVoice2-0.5B:benjamin", "benjamin"), ("FunAudioLLM/CosyVoice2-0.5B:charles", "charles"), ("FunAudioLLM/CosyVoice2-0.5B:claire", "claire"), ("FunAudioLLM/CosyVoice2-0.5B:david", "david"), ("FunAudioLLM/CosyVoice2-0.5B:diana", "diana")], null),
        new("custom", "Custom", "openai", "", null,
            [],
            [], null),
    ];
}
