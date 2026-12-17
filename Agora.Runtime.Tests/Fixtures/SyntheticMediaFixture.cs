using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Agora.Runtime.Tests;

public static class SyntheticMediaFixture
{
    public static string WritePdf(string root, int count = 6)
    {
        string path = Path.Combine(root, "synthetic.pdf");
        var objects = new List<string> { "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Count " + count + " /Kids [" +
            string.Join(" ", Enumerable.Range(0, count).Select(index => (3 + index * 2) + " 0 R")) + "] >>" };
        for (int index = 0; index < count; index++)
        {
            objects.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 400] /Resources << >> /Contents " + (4 + index * 2) + " 0 R >>");
            string drawing = (index / (double)count).ToString("0.00", CultureInfo.InvariantCulture) + " 0.4 0.8 rg 10 10 280 380 re f\n";
            objects.Add("<< /Length " + Encoding.ASCII.GetByteCount(drawing) + " >>\nstream\n" + drawing + "endstream");
        }
        var text = new StringBuilder("%PDF-1.4\n"); var offsets = new List<int> { 0 };
        for (int index = 0; index < objects.Count; index++)
        {
            offsets.Add(text.Length); text.Append(index + 1).Append(" 0 obj\n").Append(objects[index]).Append("\nendobj\n");
        }
        int xref = text.Length;
        text.Append("xref\n0 ").Append(objects.Count + 1).Append("\n0000000000 65535 f \n");
        foreach (int offset in offsets.Skip(1)) text.Append(offset.ToString("0000000000", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        text.Append("trailer\n<< /Size ").Append(objects.Count + 1).Append(" /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        File.WriteAllText(path, text.ToString(), Encoding.ASCII); return path;
    }

    public static async Task<string> WriteVideoAsync(string root, CancellationToken token, bool audio = false)
    {
        string path = Path.Combine(root, "synthetic.mp4");
        var start = new ProcessStartInfo("ffmpeg") { WorkingDirectory = root,
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        var arguments = new List<string> { "-nostdin", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=5" };
        if (audio) arguments.AddRange(["-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo", "-c:a", "aac"]);
        arguments.AddRange(["-t", "2", "-c:v", "mpeg4", "-y", path]);
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        using var cancel = token.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } });
        string error = await process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token); if (process.ExitCode != 0) throw new InvalidOperationException(error);
        return path;
    }
}
