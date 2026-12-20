using System.Runtime.CompilerServices;

namespace Agora.Execution;

public readonly record struct SpeechAudioBlock(byte[] Data, bool IsWave);

/// <summary>Raw PCM can start immediately. RIFF responses require their own format and sample rate.</summary>
public static class VoiceSpeechStream
{
    public static async IAsyncEnumerable<SpeechAudioBlock> ReadAsync(IAsyncEnumerable<byte[]> source,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        using var prefix = new MemoryStream();
        bool? wave = null;
        int total = 0;
        int carry = -1;
        await foreach (var data in source.WithCancellation(token).ConfigureAwait(false))
        {
            if (data.Length == 0) continue;
            if (data.Length > 48_000_000 - total) throw new InvalidDataException("Speech audio is too large.");
            total += data.Length;
            byte[] block = data;
            if (wave != false)
            {
                prefix.Write(data);
                if (prefix.Length < 4) continue;
                wave ??= prefix.GetBuffer().AsSpan(0, 4).SequenceEqual("RIFF"u8);
                if (wave.Value) continue;
                block = prefix.ToArray();
            }
            if (carry != -1)
            {
                block = [(byte)carry, .. block];
                carry = -1;
            }
            if (block.Length % 2 != 0)
            {
                carry = block[^1];
                block = block[..^1];
            }
            if (block.Length > 0) yield return new(block, false);
        }
        if (total < 2 || carry != -1 || (wave is null && total % 2 != 0))
            throw new InvalidDataException("Missing or incomplete PCM audio.");
        if (wave != false) yield return new(prefix.ToArray(), wave == true);
    }
}
