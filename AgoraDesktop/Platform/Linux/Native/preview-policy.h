// Separate process and context for each visible card. The content has neither
// access to the host transport nor a fetch bridge. Scripts run in an opaque
// iframe. Only the managed loader can turn allow-listed URIs into responses.
static GHashTable *requests;
static guint next_request;
static char *root, *frame;
static gboolean top_issued, frame_issued, top_allowed, frame_allowed;

static void deny(WebKitURISchemeRequest *request)
{
    GError *e = g_error_new_literal(G_IO_ERROR, G_IO_ERROR_PERMISSION_DENIED, "Blocked");
    webkit_uri_scheme_request_finish_error(request, e);
    g_error_free(e);
}

static void resource(WebKitURISchemeRequest *request, gpointer data)
{
    const char *url = webkit_uri_scheme_request_get_uri(request);
    if (!url || strlen(url) > 8192 || next_request >= 130 ||
            g_strcmp0(webkit_uri_scheme_request_get_http_method(request), "GET")) {
        deny(request);
        return;
    }
    if (!strcmp(url, root)) {
        if (top_issued) { deny(request); return; }
        top_issued = TRUE;
    } else if (!strcmp(url, frame)) {
        if (frame_issued) { deny(request); return; }
        frame_issued = TRUE;
    }
    g_hash_table_insert(requests, GUINT_TO_POINTER(++next_request), g_object_ref(request));
    send_text("resource", next_request, url);
}

static void reply(guint id, char *headers, char *body)
{
    gpointer key = GUINT_TO_POINTER(id);
    WebKitURISchemeRequest *request = g_hash_table_lookup(requests, key);
    if (!request) return;
    if (!headers || !body) {
        deny(request);
    } else {
        gsize size;
        guchar *bytes = g_base64_decode(body, &size);
        GInputStream *stream = g_memory_input_stream_new_from_data(bytes, size, g_free);
        WebKitURISchemeResponse *response = webkit_uri_scheme_response_new(stream, size);
        g_object_unref(stream);
        webkit_uri_scheme_response_set_status(response, 200, "OK");
        SoupMessageHeaders *values = soup_message_headers_new(SOUP_MESSAGE_HEADERS_RESPONSE);
        g_auto(GStrv) lines = g_strsplit(headers, "\r\n", -1);
        for (guint i = 0; lines[i]; i++) {
            char *colon = strchr(lines[i], ':');
            if (!colon) continue;
            *colon = '\0';
            char *value = g_strstrip(colon + 1);
            if (!g_ascii_strcasecmp(lines[i], "Content-Type"))
                webkit_uri_scheme_response_set_content_type(response, value);
            soup_message_headers_append(values, lines[i], value);
        }
        webkit_uri_scheme_response_set_http_headers(response, values); // takes ownership
        webkit_uri_scheme_request_finish_with_response(request, response);
        g_object_unref(response);
    }
    g_hash_table_remove(requests, key);
}

static gboolean policy(WebKitWebView *web, WebKitPolicyDecision *decision, WebKitPolicyDecisionType type, gpointer data)
{
    if (type == WEBKIT_POLICY_DECISION_TYPE_RESPONSE) return FALSE;
    if (type == WEBKIT_POLICY_DECISION_TYPE_NAVIGATION_ACTION ||
        type == WEBKIT_POLICY_DECISION_TYPE_NEW_WINDOW_ACTION) {
        WebKitNavigationAction *a = webkit_navigation_policy_decision_get_navigation_action(
            WEBKIT_NAVIGATION_POLICY_DECISION(decision));
        const char *uri = webkit_uri_request_get_uri(webkit_navigation_action_get_request(a));
        if (type == WEBKIT_POLICY_DECISION_TYPE_NAVIGATION_ACTION && !webkit_navigation_action_is_redirect(a)) {
            if (!top_allowed && !g_strcmp0(uri, root)) { top_allowed = TRUE; return FALSE; }
            if (top_allowed && !frame_allowed && !g_strcmp0(uri, frame)) { frame_allowed = TRUE; return FALSE; }
        }
        if (uri && strlen(uri) <= 4096 && webkit_navigation_action_is_user_gesture(a) &&
            !webkit_navigation_action_is_redirect(a) &&
            webkit_navigation_action_get_navigation_type(a) == WEBKIT_NAVIGATION_TYPE_LINK_CLICKED &&
            (g_str_has_prefix(uri, "https://") || g_str_has_prefix(uri, "http://")))
            send_text("link", 0, uri);
    }
    webkit_policy_decision_ignore(decision);
    return TRUE;
}

static gboolean permission(WebKitWebView *web, WebKitPermissionRequest *request, gpointer data)
{
    webkit_permission_request_deny(request);
    return TRUE;
}

static void cancel_download(WebKitWebContext *context, WebKitDownload *download, gpointer data)
{
    webkit_download_cancel(download);
}

static gboolean file_dialog(WebKitWebView *web, WebKitFileChooserRequest *request, gpointer data)
{
    webkit_file_chooser_request_cancel(request);
    return TRUE;
}

static gboolean block(WebKitWebView *web, gpointer ignored, gpointer data) { return TRUE; }

static void secure(WebKitWebContext *context, WebKitWebView *web)
{
    WebKitWebsiteDataManager *manager = webkit_web_context_get_website_data_manager(context);
    WebKitNetworkProxySettings *proxy = webkit_network_proxy_settings_new("http://127.0.0.1:0", NULL);
    webkit_website_data_manager_set_network_proxy_settings(manager, WEBKIT_NETWORK_PROXY_MODE_CUSTOM, proxy);
    webkit_network_proxy_settings_free(proxy);
    WebKitSecurityManager *security = webkit_web_context_get_security_manager(context);
    const char *schemes[] = { "agoraview", "agoraasset", "agoratile" };
    for (guint i = 0; i < G_N_ELEMENTS(schemes); i++) {
        webkit_security_manager_register_uri_scheme_as_secure(security, schemes[i]);
        webkit_security_manager_register_uri_scheme_as_cors_enabled(security, schemes[i]);
        webkit_web_context_register_uri_scheme(context, schemes[i], resource, NULL, NULL);
    }
    WebKitSettings *s = webkit_web_view_get_settings(web);
    webkit_settings_set_enable_html5_local_storage(s, FALSE);
    webkit_settings_set_enable_media_stream(s, FALSE);
    webkit_settings_set_enable_webrtc(s, FALSE);
    webkit_settings_set_enable_developer_extras(s, FALSE);
    webkit_settings_set_enable_fullscreen(s, FALSE);
    webkit_settings_set_allow_modal_dialogs(s, FALSE);
    webkit_settings_set_enable_write_console_messages_to_stdout(s, FALSE);
    webkit_settings_set_allow_file_access_from_file_urls(s, FALSE);
    webkit_settings_set_allow_universal_access_from_file_urls(s, FALSE);
    webkit_settings_set_javascript_can_access_clipboard(s, FALSE);
    webkit_settings_set_javascript_can_open_windows_automatically(s, FALSE);
    webkit_settings_set_hardware_acceleration_policy(s, WEBKIT_HARDWARE_ACCELERATION_POLICY_NEVER);
    webkit_web_view_set_is_muted(web, TRUE);
    gtk_drag_dest_unset(GTK_WIDGET(web));
    g_signal_connect(context, "download-started", G_CALLBACK(cancel_download), NULL);
    g_signal_connect(web, "decide-policy", G_CALLBACK(policy), NULL);
    g_signal_connect(web, "permission-request", G_CALLBACK(permission), NULL);
    g_signal_connect(web, "run-file-chooser", G_CALLBACK(file_dialog), NULL);
    g_signal_connect(web, "context-menu", G_CALLBACK(block), NULL);
    g_signal_connect(web, "script-dialog", G_CALLBACK(block), NULL);
}
