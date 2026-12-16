using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace AgoraDesktop;

// One 40ms PCM buffer bounds device latency and keeps Stop/seek cleanup synchronous.
internal sealed class WindowsPcmOutput : IDisposable
{
    private IntPtr _device, _header, _data;
    private bool _prepared;
    public WindowsPcmOutput()
    {
        var format = new WaveFormat { FormatTag = 1, Channels = 2, SamplesPerSecond = 48000,
            AverageBytesPerSecond = 192000, BlockAlign = 4, BitsPerSample = 16 };
        Check(waveOutOpen(out _device, uint.MaxValue, ref format, IntPtr.Zero, IntPtr.Zero, 0));
        try
        {
            _data = Marshal.AllocHGlobal(7680); _header = Marshal.AllocHGlobal(Marshal.SizeOf<WaveHeader>());
            Marshal.StructureToPtr(new WaveHeader { Data = _data, Length = 7680 }, _header, false);
            Check(waveOutPrepareHeader(_device, _header, (uint)Marshal.SizeOf<WaveHeader>())); _prepared = true;
        }
        catch { Dispose(); throw; }
    }
    public async Task WriteAsync(byte[] bytes, int count, Func<bool> playing, Func<bool> muted, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Check(playing() ? waveOutRestart(_device) : waveOutPause(_device));
        if (muted()) Array.Clear(bytes, 0, count);
        Marshal.Copy(bytes, 0, _data, count);
        var header = Marshal.PtrToStructure<WaveHeader>(_header); header.Length = (uint)count;
        Marshal.StructureToPtr(header, _header, false);
        Check(waveOutWrite(_device, _header, (uint)Marshal.SizeOf<WaveHeader>()));
        bool? paused = null;
        while ((Marshal.PtrToStructure<WaveHeader>(_header).Flags & 1) == 0)
        {
            token.ThrowIfCancellationRequested();
            bool shouldPause = !playing();
            if (paused != shouldPause) { Check(shouldPause ? waveOutPause(_device) : waveOutRestart(_device)); paused = shouldPause; }
            await Task.Delay(5, token).ConfigureAwait(false);
        }
    }
    public void Dispose()
    {
        if (_device != IntPtr.Zero)
        {
            waveOutReset(_device);
            if (_prepared) waveOutUnprepareHeader(_device, _header, (uint)Marshal.SizeOf<WaveHeader>());
            waveOutClose(_device); _device = IntPtr.Zero;
        }
        if (_header != IntPtr.Zero) { Marshal.FreeHGlobal(_header); _header = IntPtr.Zero; }
        if (_data != IntPtr.Zero) { Marshal.FreeHGlobal(_data); _data = IntPtr.Zero; }
    }
    private static void Check(uint result) { if (result != 0) throw new IOException("Windows audio output failed (" + result + ")."); }
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort FormatTag, Channels;
        public uint SamplesPerSecond, AverageBytesPerSecond;
        public ushort BlockAlign, BitsPerSample, ExtraSize;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public IntPtr Data;
        public uint Length, BytesRecorded;
        public IntPtr User;
        public uint Flags, Loops;
        public IntPtr Next, Reserved;
    }
    [DllImport("winmm.dll")] private static extern uint waveOutOpen(out IntPtr output, uint device, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] private static extern uint waveOutPrepareHeader(IntPtr output, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutWrite(IntPtr output, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutUnprepareHeader(IntPtr output, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutPause(IntPtr output);
    [DllImport("winmm.dll")] private static extern uint waveOutRestart(IntPtr output);
    [DllImport("winmm.dll")] private static extern uint waveOutReset(IntPtr output);
    [DllImport("winmm.dll")] private static extern uint waveOutClose(IntPtr output);
}
