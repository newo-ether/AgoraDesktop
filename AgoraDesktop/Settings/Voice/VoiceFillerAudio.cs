using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class VoiceFillerAudio(string root, SettingsWrites writes)
{
    private uint next;

    public string Next(string[] lines) => lines[next++ % (uint)lines.Length];

    public Task PublishAsync(string path, byte[] audio, Func<bool> isCurrent, CancellationToken token) =>
        writes.RunAsync(async () =>
        {
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, audio, token);
                token.ThrowIfCancellationRequested();
                if (isCurrent()) File.Move(temporary, path, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        });

    public static string[] Lines(VoiceCallPreferences settings, VoiceProfile? recognizer)
    {
        var language = recognizer?.PrimaryLanguage;
        if (string.IsNullOrEmpty(language)) language = Selection == "system" ? CultureInfo.CurrentUICulture.Name : Selection;
        bool chinese = settings.Language == "CHINESE" || (settings.Language == "AUTO" &&
            (language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) || language == "yue"));
        return chinese
            ? ["嗯，我看看", "好的，稍等", "这个我理一理", "让我想一下，马上说", "我查一下，稍等片刻", "我先确认一下，很快就好",
                "稍等，我把这个捋一捋", "让我整理一下思路，再跟你说"]
            : ["Let me see", "One moment", "Let me think", "I will take a look", "Hold on, let me check",
                "Let me put this together", "Give me a second to think it through", "Let me work through that and get back to you"];
    }

    public string PathFor(VoiceProfile voice, string line)
    {
        var signature = JsonSerializer.Serialize(new { voice.Id, voice.Protocol, voice.BaseUrl, voice.Model, voice.Speed, voice.Voice, voice.Language, line });
        return Path.Combine(root, "latency_filler", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature))) + ".wav");
    }
}
