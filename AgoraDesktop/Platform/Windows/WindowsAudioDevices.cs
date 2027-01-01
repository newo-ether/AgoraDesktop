using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace AgoraDesktop;

// Driver numbers are transient. Ask WinMM for the Core Audio endpoint ID
// and use its PnP friendly name instead of the 31-character legacy label.
internal sealed class WindowsAudioDevices : IAudioDevices
{
    private const uint QueryId = 0x800 + 17, QuerySize = 0x800 + 18;
    [DllImport("winmm.dll")]
    private static extern int waveOutGetNumDevs();
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveOutGetDevCapsW(nint index, [Out] byte[] caps, uint size);

    private static string OutputLabel(int index)
    {
        byte[] caps = new byte[84]; // WAVEOUTCAPSW, szPname starts after the 8-byte header.
        return waveOutGetDevCapsW(index, caps, (uint)caps.Length) == 0
            ? System.Text.Encoding.Unicode.GetString(caps, 8, 64).TrimEnd('\0') : "";
    }

    private const string Prefix = @"SWD\MMDEVAPI\";
    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid Format; public uint Id; }

    [DllImport("winmm.dll", EntryPoint = "waveInMessage")]
    private static extern uint Input(nint index, uint msg, nint data, nint size);
    [DllImport("winmm.dll", EntryPoint = "waveOutMessage")]
    private static extern uint Output(nint index, uint msg, nint data, nint size);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_PropertyW(uint node, ref PropertyKey key, out uint kind,
        [Out] byte[] bytes, ref uint length, uint flags);

    private static string? Endpoint(bool output, int index)
    {
        uint Query(uint msg, nint data, int size) =>
            output ? Output(index, msg, data, size) : Input(index, msg, data, size);
        var buffer = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            if (Query(QuerySize, buffer, 0) != 0) return null;
            int length = Marshal.ReadInt32(buffer);
            if (length is < 4 or > 65536 || length % 2 != 0) return null;
            buffer = Marshal.ReAllocHGlobal(buffer, length);
            return Query(QueryId, buffer, length) == 0
                ? Marshal.PtrToStringUni(buffer, length / 2).TrimEnd('\0') : null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static string? Label(string id)
    {
        if (CM_Locate_DevNodeW(out uint node, Prefix + id, 0) != 0) return null;
        var key = new PropertyKey { Format = new("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 14 };
        byte[] buffer = new byte[4096];
        uint length = (uint)buffer.Length;
        return CM_Get_DevNode_PropertyW(node, ref key, out var type, buffer, ref length, 0) == 0 && type == 18
            ? System.Text.Encoding.Unicode.GetString(buffer, 0, (int)length).TrimEnd('\0') : null;
    }

    // PKEY_AudioEndpoint_FormFactor may be absent on virtual endpoints.
    private static bool Headset(string id)
    {
        if (CM_Locate_DevNodeW(out uint node, Prefix + id, 0) != 0) return false;
        var key = new PropertyKey { Format = new("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), Id = 0 };
        byte[] value = new byte[sizeof(uint)];
        uint length = sizeof(uint);
        return CM_Get_DevNode_PropertyW(node, ref key, out var type, value, ref length, 0) == 0 &&
            type == 7 && length == sizeof(uint) && BitConverter.ToUInt32(value) is 3 or 5; // Headphones or Headset
    }

    public AudioEndpoint[] List(bool output)
    {
        var devices = new List<AudioEndpoint>();
        int count = output ? waveOutGetNumDevs() : WaveInEvent.DeviceCount;
        for (int i = 0; i < count; i++)
        {
            if (Endpoint(output, i) is not { Length: > 0 } id) continue;
            string name;
            try
            {
                name = Label(id) ?? (output ? OutputLabel(i) : WaveInEvent.GetCapabilities(i).ProductName);
            }
            catch (NAudio.MmException) { continue; } // Unplugged during enumeration.
            if (name.Length > 0 && Endpoint(output, i) == id) devices.Add(new(id, name, i, output && Headset(id)));
        }
        return devices.ToArray();
    }

    // Query the WinMM mapper used by playback without opening an audio stream.
    public int DefaultOutput()
    {
        const uint preferredGet = 0x2000 + 21; // DRVM_MAPPER_PREFERRED_GET
        nint data = Marshal.AllocHGlobal(2 * sizeof(int));
        try { return Output(-1, preferredGet, data, data + sizeof(int)) == 0 ? Marshal.ReadInt32(data) : -1; }
        finally { Marshal.FreeHGlobal(data); }
    }

    public int Number(bool output, string device)
    {
        if (device == "auto") return -1;
        var endpoints = List(output);
        var selected = VoiceDevices.Resolve(endpoints, device);
        return selected == "auto" ? -1 :
            Array.Find(endpoints, e => e.Id == selected)?.Number ?? throw new IOException("Audio endpoint unavailable.");
    }
}
