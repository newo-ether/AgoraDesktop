using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Agora.Execution;

internal static class Tailcat
{
    private static class Native
    {
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
        [DllImport("agoratc", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int AgoraDial([MarshalAs(UnmanagedType.LPUTF8Str)] string address, int port, byte[] nonce);

        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
        [DllImport("agoratc", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int AgoraPath([MarshalAs(UnmanagedType.LPUTF8Str)] string address, int port);

        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
        [DllImport("agoratc", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int AgoraListen([MarshalAs(UnmanagedType.LPUTF8Str)] string profile, int port,
            byte[] nonce, [Out] byte[] result);

        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
        [DllImport("agoratc", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void AgoraStop(byte[] nonce);

    }

    internal static async Task<int> AgoraPath(string address, int port) => OperatingSystem.IsLinux()
        ? await TailcatHelper.Call("path", address, port, null).ConfigureAwait(false) : Native.AgoraPath(address, port);

    internal static async Task<int> AgoraListen(string profile, int port, byte[] nonce, byte[] result) => OperatingSystem.IsLinux()
        ? await TailcatHelper.Call("listen", profile, port, nonce, result).ConfigureAwait(false) : Native.AgoraListen(profile, port, nonce, result);

    internal static void AgoraStop(byte[] nonce)
    {
        if (OperatingSystem.IsLinux()) _ = TailcatHelper.Call("stop", "", 0, nonce);
        else Native.AgoraStop(nonce);
    }

    internal static bool Valid(string address) => address.Length is >= 90 and <= 240 &&
        address.StartsWith("tc", StringComparison.Ordinal) &&
        address.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static Uri Origin(string address)
    {
        if (!Valid(address)) throw new ArgumentException("Invalid Conch server.");
        var id = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(address)));
        return new Uri($"http://{id[..32]}.tailcat.invalid:14216");
    }

    internal static HttpClient Client(string address)
    {
        var expected = Origin(address);
        return new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(40),
            ConnectCallback = (context, token) =>
            {
                if (context.DnsEndPoint.Host != expected.Host || context.DnsEndPoint.Port != expected.Port)
                    throw new IOException("Unexpected destination.");
                return Connect(address, 14216, token);
            }
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal static async ValueTask<Stream> Connect(string address, int port, CancellationToken token)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        int local = OperatingSystem.IsLinux()
            ? await TailcatHelper.Call("dial", address, port, nonce).WaitAsync(token).ConfigureAwait(false)
            : Native.AgoraDial(address, port, nonce);
        if (local <= 0) throw new IOException("Connection failed");
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(22));
            await socket.ConnectAsync(IPAddress.Loopback, local, timeout.Token).ConfigureAwait(false);
            var stream = new NetworkStream(socket, ownsSocket: true);
            await stream.WriteAsync(nonce, timeout.Token).ConfigureAwait(false);
            byte[] ready = new byte[1];
            await stream.ReadExactlyAsync(ready, timeout.Token).ConfigureAwait(false);
            if (ready[0] != 1) throw new IOException("Connection failed");
            return stream;
        }
        catch { socket.Dispose(); throw; }
    }
}
