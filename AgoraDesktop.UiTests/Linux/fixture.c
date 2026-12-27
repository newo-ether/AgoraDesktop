// UI tests only. This module is not linked, loaded or distributed by Agora.
#include <webkit2/webkit-web-extension.h>
static GWeakRef inner;
static void cleared(WebKitScriptWorld *w, WebKitWebPage *p, WebKitFrame *f, gpointer d)
{
    if (!webkit_frame_is_main_frame(f)) g_weak_ref_set(&inner, f);
}

static gboolean message(WebKitWebPage *page, WebKitUserMessage *request, gpointer ignored)
{
    if (g_strcmp0(webkit_user_message_get_name(request), "evaluate")) return FALSE;
    WebKitFrame *frame = g_weak_ref_get(&inner);
    if (!frame) return FALSE;
    JSCContext *ctx = webkit_frame_get_js_context(frame);
    const char *script = g_variant_get_string(webkit_user_message_get_parameters(request), NULL);
    JSCValue *result = jsc_context_evaluate(ctx, script, -1);
    g_autofree char *json = NULL;
    if (jsc_context_get_exception(ctx)) {
        g_printerr("JS test: %s\n", jsc_exception_get_message(jsc_context_get_exception(ctx)));
        jsc_context_clear_exception(ctx);
    } else if (!jsc_value_is_undefined(result))
        json = jsc_value_to_json(result, 0);
    webkit_user_message_send_reply(request, webkit_user_message_new("result", g_variant_new_string(json ? json : "null")));
    g_object_unref(result);
    g_object_unref(ctx);
    g_object_unref(frame);
    return TRUE;
}

static void created(WebKitWebExtension *extension, WebKitWebPage *page, gpointer ignored)
{
    g_signal_connect(page, "user-message-received", G_CALLBACK(message), NULL);
}

G_MODULE_EXPORT void webkit_web_extension_initialize(WebKitWebExtension *extension)
{
    g_weak_ref_init(&inner, NULL);
    g_signal_connect(webkit_script_world_get_default(), "window-object-cleared", G_CALLBACK(cleared), NULL);
    g_signal_connect(extension, "page-created", G_CALLBACK(created), NULL);
}
