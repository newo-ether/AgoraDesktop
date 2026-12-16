using System.Text;

namespace Agora.Storage;

public sealed partial class InstructionFileStore
{
    public async Task CreateFromMarkdownAsync(string name, Stream input, CancellationToken cancellationToken = default)
    {
        const int maximumBytes = 1_048_576;
        ArgumentNullException.ThrowIfNull(input);
        if (!name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Select a Markdown (.md) file.", nameof(name));
        string normalized = NormalizeName(name);
        using var content = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            int read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maximumBytes + 1 - (int)content.Length)), cancellationToken);
            if (read == 0) break;
            content.Write(buffer, 0, read);
            if (content.Length > maximumBytes) throw new InvalidDataException("Skill file must be 1 MB or smaller.");
        }
        string text = Utf8.GetString(content.GetBuffer(), 0, (int)content.Length);
        if (text.StartsWith('\uFEFF')) text = text[1..];
        cancellationToken.ThrowIfCancellationRequested();
        Create(normalized, text, "");
    }
}
