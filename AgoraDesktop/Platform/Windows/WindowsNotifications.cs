using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace AgoraDesktop;

// One group per conversation, so visiting one chat never clears another's toast.
// Keep native calls on an ordered background queue, including activation and removal.
internal sealed class WindowsNotifications(Func<string, bool> inVoiceCall) : IDesktopNotifications
{
    private const string AppId = "NewoEther.AgoraDesktop";
    private const string Manager = "Windows.UI.Notifications.ToastNotificationManager";
    private Task _tail = Task.CompletedTask;

    internal static string Group(string id) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)), 0, 8);

    public void Show(string id, string text) => Enqueue(id, text);
    public void Clear(string id) => Enqueue(id, null);

    private void Enqueue(string id, string? message)
    {
        if (!OperatingSystem.IsWindows()) return;
        _tail = _tail.ContinueWith(_ =>
        {
            try
            {
                if (OperatingSystem.IsWindows() && (message == null || !inVoiceCall(id)))
                    Deliver(Group(id), message);
            }
            catch (Exception error) { Trace.WriteLine("Notification unavailable: " + error.GetType().Name); }
        }, TaskScheduler.Default);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static void Deliver(string group, string? message, bool validateOnly = false)
    {
        Marshal.ThrowExceptionForHR(RoInitialize(1));
        try
        {
            using var app = new HString(AppId);
            using var key = new HString(group);
            if (message == null)
            {
                using var manager = Ref.Factory(Manager, "7ab93c52-0e48-4750-ba9d-1a4113981847");
                using var history = manager.Get();
                if (!validateOnly) history.Call(7, key.Value, app.Value);
                return;
            }

            if (!validateOnly)
            {
                using var registration = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + AppId);
                registration.SetValue("DisplayName", "Agora");
                if (Environment.ProcessPath is { } path) registration.SetValue("IconUri", path);
            }
            using var xml = new HString("<toast><visual><binding template=\"ToastGeneric\"><text>Agora</text><text>" +
                SecurityElement.Escape(message) + "</text></binding></visual></toast>");
            using var document = Ref.Activate("Windows.Data.Xml.Dom.XmlDocument");
            using var io = document.Query("6cd0e74e-ee65-4489-9ebf-ca43e87ba637");
            io.Call(6, xml.Value);
            using var dom = document.Query("f7f3a506-1e87-42d6-bcfb-b8c809fa5494");
            using var factory = Ref.Factory("Windows.UI.Notifications.ToastNotification", "04124b20-82c6-4229-b109-fd9ed4662b53");
            using var toast = factory.Create(6, dom.Value);
            using var tagged = toast.Query("9dfb9fd1-143a-490e-90bf-b9fba7132de7");
            using var tag = new HString("reply");
            tagged.Call(6, tag.Value);
            tagged.Call(8, key.Value);
            using var statics = Ref.Factory(Manager, "50ac103f-d235-4598-bbef-98fe4d1a3ad4");
            using var notifier = statics.Create(7, app.Value);
            if (!validateOnly) notifier.Call(6, toast.Value);
        }
        finally { RoUninitialize(); }
    }

    // Windows.UI.Notifications ABI. Slots 0..5 belong to IInspectable.
    private sealed class Ref(nint value) : IDisposable
    {
        internal nint Value => value;
        private delegate int InvokeOne(nint self, nint arg);
        private delegate int InvokeTwo(nint self, nint arg, nint other);
        private delegate int Read(nint self, out nint result);
        private delegate int Build(nint self, nint arg, out nint result);
        private T Slot<T>(int index) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(value), index * IntPtr.Size));
        public void Call(int slot, nint arg) => Marshal.ThrowExceptionForHR(Slot<InvokeOne>(slot)(value, arg));
        public void Call(int slot, nint arg, nint other) => Marshal.ThrowExceptionForHR(Slot<InvokeTwo>(slot)(value, arg, other));
        public Ref Get()
        {
            Marshal.ThrowExceptionForHR(Slot<Read>(6)(value, out var result));
            return new(result);
        }
        public Ref Create(int slot, nint arg)
        {
            Marshal.ThrowExceptionForHR(Slot<Build>(slot)(value, arg, out var result));
            return new(result);
        }
        public Ref Query(string interfaceId)
        {
            var iid = new Guid(interfaceId);
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(value, in iid, out var result));
            return new(result);
        }
        internal static Ref Factory(string className, string interfaceId)
        {
            using var name = new HString(className);
            var iid = new Guid(interfaceId);
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(name.Value, ref iid, out var result));
            return new(result);
        }
        internal static Ref Activate(string className)
        {
            using var name = new HString(className);
            Marshal.ThrowExceptionForHR(RoActivateInstance(name.Value, out var result));
            return new(result);
        }
        public void Dispose() => Marshal.Release(value);
    }

    private sealed class HString : IDisposable
    {
        public readonly nint Value;
        public HString(string text) => Marshal.ThrowExceptionForHR(WindowsCreateString(text, text.Length, out Value));
        public void Dispose() => WindowsDeleteString(Value);
    }

    [DllImport("combase.dll")] private static extern int RoInitialize(int mode);
    [DllImport("combase.dll")] private static extern void RoUninitialize();
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint name, ref Guid iid, out nint value);
    [DllImport("combase.dll")] private static extern int RoActivateInstance(nint name, out nint value);
    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string text, int length, out nint value);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint value);
}
