using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace AgoraDesktop;

// No command-line arguments, history files or global clear. Own one native
// notification per conversation, including across rapid Show/Clear pairs.
internal sealed class LinuxNotifications(Func<string, bool> inCall) : IDesktopNotifications
{
    private readonly Dictionary<string, IntPtr> active = new();
    private Task tail = Task.CompletedTask;
    private bool initialized;

    public void Show(string chat, string message) => Queue(chat, message);
    public void Clear(string chat) => Queue(chat, null);

    private void Queue(string id, string? message)
    {
        lock (active)
            tail = tail.ContinueWith(_ =>
            {
                try { Deliver(id, message); }
                catch (Exception e)
                {
                    System.Diagnostics.Trace.WriteLine("Desktop notification unavailable: " + e.GetType().Name);
                }
            }, TaskScheduler.Default);
    }

    private void Deliver(string id, string? message)
    {
        if (message != null && inCall(id)) return;
        if (active.Remove(id, out var previous))
        {
            try { notify_notification_close(previous, IntPtr.Zero); }
            finally { g_object_unref(previous); }
        }
        if (message is null) return;
        if (!initialized && !(initialized = notify_init("Agora") != 0)) return;
        var item = notify_notification_new("Agora", System.Security.SecurityElement.Escape(message)!, "agora-desktop");
        if (item == IntPtr.Zero) return;
        if (notify_notification_show(item, IntPtr.Zero) != 0) active[id] = item;
        else g_object_unref(item);
    }

    [DllImport("libnotify.so.4")] private static extern int notify_init(string name);
    [DllImport("libnotify.so.4")] private static extern IntPtr notify_notification_new(string title, string body, string icon);
    [DllImport("libnotify.so.4")] private static extern int notify_notification_show(IntPtr item, IntPtr error);
    [DllImport("libnotify.so.4")] private static extern int notify_notification_close(IntPtr item, IntPtr error);
    [DllImport("libgobject-2.0.so.0")] private static extern void g_object_unref(IntPtr obj);
}
