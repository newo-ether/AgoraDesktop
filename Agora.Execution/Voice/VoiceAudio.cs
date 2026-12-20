using System.Buffers.Binary;
using System.Text.RegularExpressions;

namespace Agora.Execution;

public static class VoiceAudio
{
    public const int Rate = 16000;
    public const int FrameMilliseconds = 20;
    public const int FrameBytes = Rate * FrameMilliseconds * 2 / 1000;

    public static byte[] Wave(ReadOnlySpan<byte> pcm, int rate = Rate)
    {
        var result = new byte[44 + pcm.Length];
        "RIFF"u8.CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), result.Length - 8);
        "WAVEfmt "u8.CopyTo(result.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(16), 16);
        result[20] = result[22] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(24), rate);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(28), rate * 2);
        result[32] = 2;
        result[34] = 16;
        "data"u8.CopyTo(result.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(40), pcm.Length);
        pcm.CopyTo(result.AsSpan(44));
        return result;
    }

    public static byte[] Chime()
    {
        byte[] pcm = new byte[Rate / 2];
        for (int i = 0; i < pcm.Length / 2; i++)
        {
            double t = (double)i / Rate;
            var amplitude = Math.Min(1, t * 100) * Math.Exp(-19 * t);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)(4200 * amplitude * Math.Sin(2 * Math.PI * 660 * t)));
        }
        return Wave(pcm);
    }

    public static double Level(ReadOnlySpan<byte> pcm)
    {
        double sum = 0;
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            double sample = BinaryPrimitives.ReadInt16LittleEndian(pcm[i..]) / 32768d;
            sum += sample * sample;
        }
        return 10 * Math.Log10(Math.Max(1e-10, sum / Math.Max(1, pcm.Length / 2)));
    }
}

public enum VoiceInterruption { Resume, Stop, Send }

public sealed class VoiceTurnDetector(VoiceCallPreferences preferences, int maxSeconds)
{
    private readonly Queue<byte[]> before = new();
    private readonly MemoryStream speech = new();
    private double floor = -60;
    private int onset, quiet, active;
    public bool Speaking => speech.Length > 0;
    public bool Interrupted { get; private set; }
    public void Reset()
    {
        before.Clear(); speech.SetLength(0);
        onset = quiet = active = 0;
        Interrupted = false;
    }

    // PCM16 mono, 20ms frames. Keep the attack in a short ring even before voice activity is confirmed.
    public byte[]? Push(ReadOnlySpan<byte> frame, bool playback)
    {
        if (frame.Length != VoiceAudio.FrameBytes) throw new ArgumentException("Expected a 20 ms audio frame.");
        if (playback && !preferences.BargeIn) { Reset(); return null; }
        var level = VoiceAudio.Level(frame);
        // Raise both playback gates by 4 dB, including in quiet rooms where the
        // absolute threshold dominates. Preserve brief, intentional stop cues.
        double threshold = playback
            ? Math.Max(-37, floor + preferences.MarginDb) + 4
            : Math.Max(-51, floor + 8);
        bool voiced = level > threshold;
        if (!Speaking)
        {
            before.Enqueue(frame.ToArray());
            if (before.Count > 13) before.Dequeue();
            if (!voiced) floor = Math.Clamp(.97 * floor + .03 * level, -75, -32);
            onset = voiced ? onset + VoiceAudio.FrameMilliseconds : 0;
            if (onset < (playback ? 160 : 80)) return null;
            active = onset;
            Interrupted = playback;
            foreach (var chunk in before) speech.Write(chunk);
            before.Clear();
            return null;
        }
        speech.Write(frame);
        if (voiced) { active += VoiceAudio.FrameMilliseconds; quiet = 0; }
        else quiet += VoiceAudio.FrameMilliseconds;
        if (quiet < preferences.SilenceMs && speech.Length < maxSeconds * VoiceAudio.Rate * 2) return null;
        var turn = active >= 160 ? VoiceAudio.Wave(speech.GetBuffer().AsSpan(0, (int)speech.Length)) : null;
        Reset();
        return turn;
    }

    public static bool IsSpeech(string text)
    {
        var value = text.Trim().ToLowerInvariant();
        return value.Any(char.IsLetterOrDigit) && !Regex.IsMatch(value,
            @"^[\[(（【](?:blank[_ ]audio|noise|silence|music|inaudible|音乐|噪音|噪声|杂音|静音|无语音)[\])）】]$");
    }

    public static VoiceInterruption Classify(string text)
    {
        if (!IsSpeech(text)) return VoiceInterruption.Resume;
        var value = Regex.Replace(text.ToLowerInvariant(), @"[\s\p{P}\p{S}]+", "");
        return value switch
        {
            "" or "嗯" or "嗯嗯" or "嗯哼" or "啊" or "哦" or "噢" or "喔" or "好" or "好的" or "好吧" or "行" or "行吧" or
            "对" or "对对" or "对的" or "是的" or "是" or "没错" or "明白" or "知道了" or "了解" or "可以" or "没问题" or
            "有道理" or "继续" or "接着说" or "然后呢" or "ok" or "okay" or "yes" or "sure" or "yeah" or "right" or "mhm" or "uhhuh" or "yep" or "mm" or "mmm" or "hmm" or "gotit" or "isee" or "cool" or "alright" or "goon" or "continue" => VoiceInterruption.Resume,
            "停" or "停止" or "停下" or "停一下" or "暂停" or "别说了" or "不用读了" or "stop" or "pause" or "stopreading" or "pleasestop" or "wait" or "holdon" or "shutup" or "quiet" or "nevermind" or "cancel" or "enough" or
            "不要说了" or "不用说了" or "先停" or "先停一下" or "等一下" or "等等" or "等会" or "打住" or "算了" or "闭嘴" or "安静" or "先别说" => VoiceInterruption.Stop,
            _ => VoiceInterruption.Send
        };
    }
}
