using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using Agora.Execution;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using HarfBuzzSharp;

namespace AgoraDesktop;

// Avalonia's stream loader sees only the default face of a variable font. Use the same
// resource as the WebUI and let HarfBuzz resolve the requested wght position in memory.
public sealed class AgoraFontCollection : FontCollectionBase
{
    private readonly HashSet<int> _loaded = [400];
    public override Uri Key { get; } = new("fonts:Agora");

    public static void Register() => FontManager.Current.AddFontCollection(new AgoraFontCollection());

    private static Stream OpenFont() => typeof(WebUiService).Assembly
        .GetManifestResourceStream("WebUi/Fonts/mioutfit_variable.ttf")
        ?? throw new InvalidDataException("Missing Mi Outfit font.");

    private AgoraFontCollection()
    {
        using var source = OpenFont();
        if (!TryAddGlyphTypeface(source, out _)) throw new InvalidDataException("Invalid Mi Outfit font.");
    }

    public override bool TryGetGlyphTypeface(string familyName, FontStyle style, FontWeight weight,
        FontStretch stretch, [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
    {
        int position = Math.Clamp((int)weight, 200, 700);
        if (familyName.Equals("Mi Outfit", StringComparison.OrdinalIgnoreCase))
        {
            // Bound the number of live faces even if a document supplies arbitrary CSS weights.
            position = (position + 50) / 100 * 100;
            lock (_loaded)
            {
                if (!_loaded.Contains(position))
                {
                    using var stream = OpenFont();
                    using var blob = Blob.FromStream(stream);
                    using var face = new Face(blob, 0);
                    using var instance = ResolveWeight(face, position);
                    if (!TryAddGlyphTypeface(instance, out var resolved) || (int)resolved.Weight != position)
                        throw new InvalidDataException("Could not resolve Mi Outfit weight.");
                    _loaded.Add(position);
                }
            }
            weight = (FontWeight)position;
        }
        return base.TryGetGlyphTypeface(familyName, style, weight, stretch, out glyphTypeface);
    }

    // HarfBuzzSharp ships the subset API in its native library but has no managed wrapper.
    // Keep every glyph and layout table. No generated font is written to disk.
    private static Stream ResolveWeight(Face source, int weight)
    {
        nint input = hb_subset_input_create_or_fail(), output = 0, blob = 0;
        if (input == 0) throw new OutOfMemoryException();
        try
        {
            hb_subset_input_keep_everything(input);
            const uint weightTag = 0x77676874; // wght
            if (hb_subset_input_pin_axis_location(input, source.Handle, weightTag, weight) == 0 ||
                (output = hb_subset_or_fail(source.Handle, input)) == 0 ||
                (blob = hb_face_reference_blob(output)) == 0)
                throw new InvalidDataException("Invalid Mi Outfit variation.");
            var data = hb_blob_get_data(blob, out uint length);
            if (data == 0 || length == 0) throw new InvalidDataException("Empty font instance.");
            byte[] bytes = GC.AllocateUninitializedArray<byte>(checked((int)length));
            Marshal.Copy(data, bytes, 0, bytes.Length);
            return new MemoryStream(bytes, writable: false);
        }
        finally
        {
            if (blob != 0) hb_blob_destroy(blob);
            if (output != 0) hb_face_destroy(output);
            hb_subset_input_destroy(input);
            GC.KeepAlive(source);
        }
    }

    private const string Library = "libHarfBuzzSharp";
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint hb_subset_input_create_or_fail();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void hb_subset_input_keep_everything(nint input);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int hb_subset_input_pin_axis_location(nint input, nint face, uint tag, float value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint hb_subset_or_fail(nint face, nint input);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint hb_face_reference_blob(nint face);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint hb_blob_get_data(nint blob, out uint length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void hb_blob_destroy(nint blob);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void hb_face_destroy(nint face);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void hb_subset_input_destroy(nint input);
}
