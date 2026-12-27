// GTK3 and WebKit run outside the Avalonia process (including GtkWindowControls).
#include <stdlib.h>
#include <stdio.h>
#include <string.h>
#include <locale.h>
#include <math.h>
#include <signal.h>
#include <sys/prctl.h>
#include <unistd.h>
#include <gtk/gtk.h>
#include <gdk/gdkx.h>
#include <webkit2/webkit2.h>

static GtkWidget *host;
static WebKitWebView *web;
static gboolean visible, fixture;
static int left, top;

static void send_encoded(const char *kind, guint id, const char *value)
{
    printf("%s %u %s\n", kind, id, value);
    fflush(stdout);
}

static void send_text(const char *kind, guint id, const char *value)
{
    g_autofree char *encoded = g_base64_encode((const guchar *)value, strlen(value));
    send_encoded(kind, id, encoded);
}

static char *decode(const char *value)
{
    gsize n;
    g_autofree guchar *data = g_base64_decode(value, &n);
    return data ? g_strndup((char *)data, n) : g_strdup("");
}

#include "preview-policy.h"

static void load(WebKitWebView *view, WebKitLoadEvent event, gpointer arg)
{
    if (event == WEBKIT_LOAD_FINISHED)
        send_encoded(top_issued && frame_issued ? "ready" : "error", 0, "-");
}

static void title(WebKitWebView *view, GParamSpec *spec, gpointer data)
{
    const char *text = webkit_web_view_get_title(view);
    if (text && strlen(text) <= 92) send_text("title", 0, text);
}

static void terminated(WebKitWebView *view, WebKitWebProcessTerminationReason reason, gpointer data)
{
    gtk_main_quit();
}

static cairo_status_t write_png(void *result, const unsigned char *bytes, unsigned int n)
{
    GByteArray *buffer = result;
    if (buffer->len + (gsize)n > 64000000) return CAIRO_STATUS_WRITE_ERROR;
    g_byte_array_append(buffer, bytes, n);
    return CAIRO_STATUS_SUCCESS;
}

static void snapshot(GObject *source, GAsyncResult *result, gpointer key)
{
    guint id = GPOINTER_TO_UINT(key);
    cairo_surface_t *surface = webkit_web_view_get_snapshot_finish(web, result, NULL);
    GByteArray *bytes = g_byte_array_new();
    if (surface && cairo_surface_write_to_png_stream(surface, write_png, bytes) == CAIRO_STATUS_SUCCESS) {
        g_autofree char *text = g_base64_encode(bytes->data, bytes->len);
        send_encoded("result", id, text);
    } else send_encoded("error", id, "-");
    if (surface) cairo_surface_destroy(surface);
    g_byte_array_free(bytes, TRUE);
}

static void place(void)
{
    // Retain the browsing context while Avalonia moves a frozen frame in the list.
    GdkWindow *window = gtk_widget_get_window(host);
    gdk_window_move(window, visible ? left : -30000, visible ? top : -30000);
    gdk_display_flush(gdk_window_get_display(window));
}

static gboolean position(const char *line)
{
    int width, height, radius;
    double zoom;
    cairo_rectangle_int_t clip;
    if (sscanf(line, "position %d %d %d %d %d %d %d %d %d %lf", &left, &top, &width, &height,
            &clip.x, &clip.y, &clip.width, &clip.height, &radius, &zoom) != 10 ||
            width < 1 || width > 24000 || height < 1 || height > 24000 || radius < 0 || radius > 1024 ||
            !isfinite(zoom) || zoom <= 0 || zoom > 10) return FALSE;
    gtk_window_resize(GTK_WINDOW(host), width, height);
    webkit_web_view_set_zoom_level(web, zoom);
    cairo_region_t *region = cairo_region_create_rectangle(&clip);
    // Intersect the visible viewport with the actual bottom corners of the card.
    for (int i = 0; i < radius; ++i) {
        double dy = radius - i - .5;
        int indent = (int)round(radius - sqrt((double)radius * radius - dy * dy));
        cairo_rectangle_int_t a = { 0, height - 1 - i, indent, 1 };
        cairo_region_subtract_rectangle(region, &a);
        a.x = width - indent;
        cairo_region_subtract_rectangle(region, &a);
    }
    gtk_widget_shape_combine_region(host, region);
    gtk_widget_input_shape_combine_region(host, region);
    cairo_region_destroy(region);
    place();
    return TRUE;
}

// UI tests use a WebKit web-process extension, built only into the UI test project.
// There is no evaluation callback, message channel or host object on the page.
static void evaluated(GObject *source, GAsyncResult *result, gpointer key)
{
    guint id = GPOINTER_TO_UINT(key);
    WebKitUserMessage *answer = webkit_web_view_send_message_to_page_finish(web, result, NULL);
    if (!answer || g_strcmp0(webkit_user_message_get_name(answer), "result") != 0)
        send_encoded("error", id, "-");
    else send_text("result", id, g_variant_get_string(webkit_user_message_get_parameters(answer), NULL));
    g_clear_object(&answer);
}

static void test_wheel(guint id, double delta, int y)
{
    GdkEvent *event = gdk_event_new(GDK_SCROLL);
    GdkWindow *win = gtk_widget_get_window(GTK_WIDGET(web));
    GdkSeat *seat = gdk_display_get_default_seat(gdk_window_get_display(win));
    event->scroll.window = g_object_ref(win);
    event->scroll.time = GDK_CURRENT_TIME;
    event->scroll.x = 35;
    event->scroll.y = y;
    event->scroll.direction = delta > 0 ? GDK_SCROLL_DOWN : GDK_SCROLL_UP;
    gdk_event_set_device(event, gdk_seat_get_pointer(seat));
    gtk_widget_event(GTK_WIDGET(web), event);
    gdk_event_free(event);
    send_encoded("result", id, "-");
}

static gboolean command(char *line)
{
    g_auto(GStrv) parts = g_strsplit(line, " ", 4);
    unsigned n = g_strv_length(parts);
    if (!n) return FALSE;
    guint id = n > 1 ? g_ascii_strtoull(parts[1], NULL, 10) : 0;
    if (!strcmp(parts[0], "start") && n == 2 && !top_allowed) {
        g_autofree char *js = decode(parts[1]);
        WebKitUserScript *script = webkit_user_script_new(js, WEBKIT_USER_CONTENT_INJECT_ALL_FRAMES,
            WEBKIT_USER_SCRIPT_INJECT_AT_DOCUMENT_START, NULL, NULL);
        webkit_user_content_manager_add_script(webkit_web_view_get_user_content_manager(web), script);
        webkit_user_script_unref(script);
        webkit_web_view_load_uri(web, root);
    } else if (!strcmp(parts[0], "position")) return position(line);
    else if (!strcmp(parts[0], "show")) { visible = TRUE; place(); }
    else if (!strcmp(parts[0], "hide")) { visible = FALSE; place(); }
    else if (!strcmp(parts[0], "capture") && id)
        webkit_web_view_get_snapshot(web, WEBKIT_SNAPSHOT_REGION_VISIBLE, WEBKIT_SNAPSHOT_OPTIONS_NONE,
            NULL, snapshot, GUINT_TO_POINTER(id));
    else if (!strcmp(parts[0], "data") && n == 4) {
        g_autofree char *headers = decode(parts[2]);
        reply(id, headers, parts[3]);
    } else if (!strcmp(parts[0], "deny")) reply(id, NULL, NULL);
    else if (fixture && !strcmp(parts[0], "evaluate") && n == 3) {
        g_autofree char *script = decode(parts[2]);
        webkit_web_view_send_message_to_page(web, webkit_user_message_new("evaluate", g_variant_new_string(script)),
            NULL, evaluated, GUINT_TO_POINTER(id));
    } else if (fixture && !strcmp(parts[0], "wheel") && n == 4) {
        test_wheel(id, g_ascii_strtod(parts[2], NULL), atoi(parts[3]));
    } else return FALSE;
    return TRUE;
}

static gboolean input(GIOChannel *channel, GIOCondition condition, gpointer data)
{
    g_autofree char *line = NULL;
    gsize length;
    if ((condition & (G_IO_ERR | G_IO_HUP)) ||
        g_io_channel_read_line(channel, &line, &length, NULL, NULL) != G_IO_STATUS_NORMAL ||
        length > 12500000 || !command(g_strchomp(line))) {
        gtk_main_quit();
        return G_SOURCE_REMOVE;
    }
    return G_SOURCE_CONTINUE;
}

int main(int argc, char **argv)
{
    if (argc < 5 || argc > 6 || prctl(PR_SET_PDEATHSIG, SIGTERM) < 0 || getppid() == 1) return 1;
    gtk_init(&argc, &argv);
    setlocale(LC_NUMERIC, "C");
    Window parent = g_ascii_strtoull(argv[1], NULL, 10);
    root = argv[2];
    frame = g_strconcat(root, "frame", NULL);
    GdkRGBA background;
    if (!parent || !g_str_has_prefix(root, "agoraview://") || !gdk_rgba_parse(&background, argv[3])) return 2;
    g_object_set(gtk_settings_get_default(), "gtk-application-prefer-dark-theme", atoi(argv[4]) != 0, NULL);
    requests = g_hash_table_new_full(g_direct_hash, g_direct_equal, NULL, g_object_unref);
    WebKitWebContext *context = webkit_web_context_new_ephemeral();
    webkit_web_context_set_sandbox_enabled(context, TRUE);
    if (!webkit_web_context_get_sandbox_enabled(context)) return 3;
    fixture = argc == 6;
    if (fixture) webkit_web_context_set_web_extensions_directory(context, argv[5]);
    web = WEBKIT_WEB_VIEW(webkit_web_view_new_with_context(context));
    secure(context, web);
    webkit_web_view_set_background_color(web, &background);
    g_signal_connect(web, "load-changed", G_CALLBACK(load), NULL);
    g_signal_connect(web, "notify::title", G_CALLBACK(title), NULL);
    g_signal_connect(web, "web-process-terminated", G_CALLBACK(terminated), NULL);

    host = gtk_window_new(GTK_WINDOW_POPUP);
    gtk_window_set_decorated(GTK_WINDOW(host), FALSE);
    gtk_window_set_focus_on_map(GTK_WINDOW(host), FALSE);
    gtk_container_add(GTK_CONTAINER(host), GTK_WIDGET(web));
    gtk_window_move(GTK_WINDOW(host), -30000, -30000);
    gtk_widget_realize(host);
    GdkWindow *window = gtk_widget_get_window(host);
    Display *display = GDK_WINDOW_XDISPLAY(window);
    Window child = GDK_WINDOW_XID(window);
    XReparentWindow(display, child, parent, -30000, -30000);
    XFlush(display);
    gtk_widget_show_all(host);
    printf("host 0 %lu\n", child);
    fflush(stdout);
    GIOChannel *channel = g_io_channel_unix_new(0);
    g_io_add_watch(channel, G_IO_IN | G_IO_HUP | G_IO_ERR, input, NULL);
    gtk_main();
    g_io_channel_unref(channel);
    GdkDisplay *gdk = gdk_window_get_display(window);
    gdk_x11_display_error_trap_push(gdk);
    gtk_widget_destroy(host);
    gdk_display_sync(gdk);
    gdk_x11_display_error_trap_pop_ignored(gdk);
    g_hash_table_unref(requests);
    g_object_unref(context);
    g_free(frame);
    return 0;
}
