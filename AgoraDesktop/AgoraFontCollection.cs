using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using Agora.Execution;
using Avalonia.Media;
using Avalonia.Media.Fonts;

namespace AgoraDesktop;

// Avalonia's stream loader sees only the default face of a variable font. Use the same
// resource as the WebUI and let HarfBuzz resolve the requested wght position in memory.
public sealed class AgoraFontCollection : FontCollectionBase
{
    private readonly HashSet<int> _loaded = [400];
    private static readonly object SourceGate = new();
    private static byte[]? _source;
    public override Uri Key { get; } = new("fonts:Agora");

    public static FontFamily Code { get; } = new("avares://AgoraDesktop/Assets/Fonts#JetBrains Mono, fonts:Agora#Mi Outfit");

    public static void Register() => FontManager.Current.AddFontCollection(new AgoraFontCollection());

    private static byte[] Source
    {
        get
        {
            if (_source is { } cached) return cached;
            lock (SourceGate)
            {
                if (_source is { } raced) return raced;
                using var stream = typeof(WebUiService).Assembly
                    .GetManifestResourceStream("WebUi/Fonts/mioutfit_variable.ttf")
                    ?? throw new InvalidDataException("Missing Mi Outfit font.");
                byte[] data = GC.AllocateUninitializedArray<byte>(checked((int)stream.Length));
                stream.ReadExactly(data);
                _source = data;
                return data;
            }
        }
    }

    private AgoraFontCollection()
    {
        if (!TryAddGlyphTypeface(new MemoryStream(Source, writable: false), out _))
            throw new InvalidDataException("Invalid Mi Outfit font.");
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
                    using var instance = ResolveWeight(position);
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
    // The source blob is created through raw HarfBuzz calls with HB_MEMORY_MODE_DUPLICATE so
    // the font bytes are copied into native memory instead of aliasing a managed stream that
    // a compacting GC can move or free mid-subset.
    private static MemoryStream ResolveWeight(int weight)
    {
        nint sourceBlob = 0, face = 0, input = 0, output = 0, blob = 0;
        byte[] data = Source;
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            sourceBlob = hb_blob_create(pin.AddrOfPinnedObject(), (uint)data.Length, 0, 0, 0);
            if (sourceBlob != 0) face = hb_face_create(sourceBlob, 0);
        }
        finally
        {
            pin.Free();
        }
        if (sourceBlob == 0 || face == 0)
        {
            if (face != 0) hb_face_destroy(face);
            if (sourceBlob != 0) hb_blob_destroy(sourceBlob);
            throw new InvalidDataException("Invalid Mi Outfit font.");
        }
        try
        {
            input = hb_subset_input_create_or_fail();
            if (input == 0) throw new OutOfMemoryException();
            hb_subset_input_keep_everything(input);
            const uint weightTag = 0x77676874; // wght
            if (hb_subset_input_pin_axis_location(input, face, weightTag, weight) == 0 ||
                (output = hb_subset_or_fail(face, input)) == 0 ||
                (blob = hb_face_reference_blob(output)) == 0)
                throw new InvalidDataException("Invalid Mi Outfit variation.");
            nint dataPtr = hb_blob_get_data(blob, out uint length);
            if (dataPtr == 0 || length == 0) throw new InvalidDataException("Empty font instance.");
            byte[] bytes = GC.AllocateUninitializedArray<byte>(checked((int)length));
            Marshal.Copy(dataPtr, bytes, 0, bytes.Length);
            return new MemoryStream(bytes, writable: false);
        }
        finally
        {
            if (blob != 0) hb_blob_destroy(blob);
            if (output != 0) hb_face_destroy(output);
            if (input != 0) hb_subset_input_destroy(input);
            hb_face_destroy(face);
            hb_blob_destroy(sourceBlob);
        }
    }

    private const string Library = "libHarfBuzzSharp";
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint hb_blob_create(nint data, uint length, int mode, nint userData, nint destroy);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint hb_face_create(nint blob, uint index);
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
