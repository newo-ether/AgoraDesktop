// GtkWindowControls owns layout, styling, hover, accessibility, and activation.
// Keep GTK's main loop independent from Avalonia and from the WebKit GTK3 process.
#include <gtk/gtk.h>
#include <gdk/x11/gdkx.h>
#include <X11/Xlib.h>
#include <stdio.h>
#include <stdlib.h>

static GtkWindow *host;
static GtkWidget *controls;
static GtkCssProvider *css;
static GMainLoop *loop;
static int width, height, maximized, dark = -1;
static unsigned background;

static void action(GSimpleAction *a, GVariant *param, gpointer data)
{
    puts(g_action_get_name(G_ACTION(a)));
    fflush(stdout);
}

static void appearance(void)
{
    GtkSettings *settings = gtk_settings_get_default();
    g_object_set(settings, "gtk-application-prefer-dark-theme", dark, NULL);
    int button = MAX(1, width / 3 - 14);
    int icon = CLAMP(height / 2, 12, 48);
    char style[512];
    g_snprintf(style, sizeof style,
               "window { background-color: #%06x; border: none; box-shadow: none; }"
               "windowcontrols { padding: 0 3px; margin: 0; }"
               "windowcontrols button { min-width: %dpx; }"
               "windowcontrols image { -gtk-icon-size: %dpx; }", background & 0xffffff, button, icon);
    gtk_css_provider_load_from_data(css, style, -1);
    for (GtkWidget *b = gtk_widget_get_first_child(controls); b; b = gtk_widget_get_next_sibling(b)) {
        if (!GTK_IS_BUTTON(b) || !gtk_widget_has_css_class(b, "maximize")) continue;
        GtkWidget *image = gtk_button_get_child(GTK_BUTTON(b));
        if (GTK_IS_IMAGE(image))
            gtk_image_set_from_icon_name(GTK_IMAGE(image),
                maximized ? "window-restore-symbolic" : "window-maximize-symbolic");
        gtk_accessible_update_property(GTK_ACCESSIBLE(b), GTK_ACCESSIBLE_PROPERTY_LABEL,
            g_dgettext("gtk40", maximized ? "Restore" : "Maximize"), -1);
    }
    gtk_widget_set_size_request(GTK_WIDGET(host), width, height);
    gtk_window_set_default_size(host, width, height);
}

static gboolean state(GIOChannel *input, GIOCondition condition, gpointer data)
{
    char *line = NULL;
    if ((condition & (G_IO_ERR | G_IO_HUP)) ||
        g_io_channel_read_line(input, &line, NULL, NULL, NULL) != G_IO_STATUS_NORMAL) {
        g_main_loop_quit(loop);
        return G_SOURCE_REMOVE;
    }
    int n = sscanf(line, "%d %d %x %d %d", &width, &height, &background, &dark, &maximized);
    g_free(line);
    if (n != 5 || width < 1 || height < 1 || width > 1024 || height > 256) {
        g_main_loop_quit(loop);
        return G_SOURCE_REMOVE;
    }
    appearance();
    if (!gtk_widget_get_visible(GTK_WIDGET(host))) {
        gtk_widget_set_visible(GTK_WIDGET(host), TRUE);
        // GTK populates the button children on map. Apply the restore icon
        // and accessibility label on the very first maximized frame too.
        appearance();
        puts("ready");
        fflush(stdout);
    }
    return G_SOURCE_CONTINUE;
}

int main(int argc, char **argv)
{
    if (argc != 2 || !gtk_init_check()) return 1;
    Window parent = strtoul(argv[1], NULL, 10);
    GdkDisplay *display = gdk_display_get_default();
    if (!parent || !GDK_IS_X11_DISPLAY(display)) return 2;
    Display *dpy = gdk_x11_display_get_xdisplay(display);
    host = GTK_WINDOW(gtk_window_new());
    gtk_window_set_decorated(host, FALSE);
    gtk_widget_set_focusable(GTK_WIDGET(host), FALSE);
    controls = gtk_window_controls_new(GTK_PACK_END);
    gtk_window_controls_set_decoration_layout(GTK_WINDOW_CONTROLS(controls), ":minimize,maximize,close");
    gtk_widget_set_halign(controls, GTK_ALIGN_END);
    gtk_window_set_child(host, controls);
    GSimpleActionGroup *actions = g_simple_action_group_new();
    const char *names[] = { "minimize", "toggle-maximized", "close" };
    for (size_t i = 0; i < G_N_ELEMENTS(names); i++) {
        GSimpleAction *a = g_simple_action_new(names[i], NULL);
        g_signal_connect(a, "activate", G_CALLBACK(action), NULL);
        g_action_map_add_action(G_ACTION_MAP(actions), G_ACTION(a));
        g_object_unref(a);
    }
    gtk_widget_insert_action_group(controls, "window", G_ACTION_GROUP(actions));
    g_object_unref(actions);
    css = gtk_css_provider_new();
    gtk_style_context_add_provider_for_display(display, GTK_STYLE_PROVIDER(css),
                                               GTK_STYLE_PROVIDER_PRIORITY_APPLICATION);
    gtk_widget_realize(GTK_WIDGET(host));
    GdkSurface *surface = gtk_native_get_surface(GTK_NATIVE(host));
    Window child = gdk_x11_surface_get_xid(surface);
    XSetWindowAttributes attr = { .override_redirect = True };
    XChangeWindowAttributes(dpy, child, CWOverrideRedirect, &attr);
    XReparentWindow(dpy, child, parent, 0, 0);
    XFlush(dpy);

    loop = g_main_loop_new(NULL, FALSE);
    GIOChannel *input = g_io_channel_unix_new(0);
    g_io_add_watch(input, G_IO_IN | G_IO_HUP | G_IO_ERR, state, NULL);
    g_main_loop_run(loop);
    g_io_channel_unref(input);
    g_main_loop_unref(loop);
    // The embedding app and GTK own different X connections. The parent can
    // already have destroyed its child before GTK unmaps it on shutdown.
    gdk_x11_display_error_trap_push(display);
    gtk_window_destroy(host);
    gdk_display_sync(display);
    gdk_x11_display_error_trap_pop_ignored(display);
    g_object_unref(css);
    return 0;
}
