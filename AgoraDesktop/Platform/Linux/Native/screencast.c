// A single permission-bound Wayland stream. No persistence, restore token,
// input devices or audio. The portal revokes access on session or process exit.
#include <gio/gio.h>
#include <gst/gst.h>
#include <libportal/portal.h>
#include <sys/prctl.h>
#include <signal.h>
#include <unistd.h>

static GMainLoop *loop;
static XdpSession *session;
static GstElement *pipeline;
static int status = 1;

static void done(int code)
{
    status = code;
    g_main_loop_quit(loop);
}

static gboolean message(GstBus *bus, GstMessage *msg, gpointer data)
{
    if (GST_MESSAGE_TYPE(msg) == GST_MESSAGE_EOS) done(0);
    if (GST_MESSAGE_TYPE(msg) == GST_MESSAGE_ERROR) done(1);
    return G_SOURCE_CONTINUE;
}

static void closed(XdpSession *source, gpointer data)
{
    done(2);
}

static void started(GObject *source, GAsyncResult *result, gpointer data)
{
    g_autoptr(GError) err = NULL;
    if (!xdp_session_start_finish(session, result, &err)) {
        done(g_error_matches(err, G_IO_ERROR, G_IO_ERROR_CANCELLED) ? 2 : 1);
        return;
    }
    GVariant *streams = xdp_session_get_streams(session);
    if (!streams || g_variant_n_children(streams) != 1) { done(1); return; }
    guint node;
    g_variant_get_child(streams, 0, "(ua{sv})", &node, NULL);
    int fd = xdp_session_open_pipewire_remote(session);
    if (fd < 0) { done(1); return; }
    // A desktop can be entirely static, with no duration or second buffer.
    // Keep the newest frame and bound work without waiting for another one.
    g_autofree char *spec = g_strdup_printf(
        "pipewiresrc fd=%d path=%u do-timestamp=true ! video/x-raw,pixel-aspect-ratio=1/1 ! queue max-size-buffers=1 max-size-time=0 max-size-bytes=0 leaky=downstream ! "
        "identity sleep-time=200000 ! videoconvertscale add-borders=false ! "
        "video/x-raw,format=I420,width=(int)[1,1280],height=(int)[1,1280],pixel-aspect-ratio=1/1 ! "
        "jpegenc quality=82 ! fdsink fd=1 sync=false", fd, node);
    pipeline = gst_parse_launch(spec, &err);
    if (!pipeline || err) { done(1); return; }
    GstBus *bus = gst_element_get_bus(pipeline);
    gst_bus_add_watch(bus, message, NULL);
    gst_object_unref(bus);
    if (gst_element_set_state(pipeline, GST_STATE_PLAYING) == GST_STATE_CHANGE_FAILURE)
        done(1);
}

static void created(GObject *source, GAsyncResult *result, gpointer data)
{
    g_autoptr(GError) err = NULL;
    session = xdp_portal_create_screencast_session_finish(XDP_PORTAL(source), result, &err);
    if (!session) { done(g_error_matches(err, G_IO_ERROR, G_IO_ERROR_CANCELLED) ? 2 : 1); return; }
    g_signal_connect(session, "closed", G_CALLBACK(closed), NULL);
    xdp_session_start(session, NULL, NULL, started, NULL);
}

int main(void)
{
    if (prctl(PR_SET_PDEATHSIG, SIGTERM) < 0 || getppid() == 1) return 1;
    gst_init(NULL, NULL);
    g_autoptr(XdpPortal) portal = xdp_portal_new();
    loop = g_main_loop_new(NULL, FALSE);
    xdp_portal_create_screencast_session(portal, XDP_OUTPUT_MONITOR | XDP_OUTPUT_WINDOW,
        XDP_SCREENCAST_FLAG_NONE, XDP_CURSOR_MODE_EMBEDDED, XDP_PERSIST_MODE_NONE,
        NULL, NULL, created, NULL);
    g_main_loop_run(loop);
    if (pipeline) {
        gst_element_set_state(pipeline, GST_STATE_NULL);
        gst_object_unref(pipeline);
    }
    if (session) {
        g_signal_handlers_disconnect_by_func(session, G_CALLBACK(closed), NULL);
        xdp_session_close(session);
        g_object_unref(session);
    }
    g_main_loop_unref(loop);
    return status;
}
