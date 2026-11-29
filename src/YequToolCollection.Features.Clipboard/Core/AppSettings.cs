using System.Collections.Frozen;
using System.Globalization;

namespace YequToolCollection.Features.Clipboard.Core;

public sealed class AppSettings
{
    public const string AutostartPendingKey = "app.autostart_pending";

    private static readonly FrozenDictionary<string, string> Common = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["app.app_cleanup_policies"] = "[]",
        ["app.capture_files"] = "false",
        ["app.capture_rich_text"] = "false",
        ["app.cleanup_rules"] = "",
        ["app.color_mode"] = "system",
        ["app.custom_background"] = "",
        ["app.deduplicate"] = "true",
        ["app.delete_after_paste"] = "false",
        ["app.edge_docking"] = "false",
        ["app.hide_dock_icon"] = "false",
        ["app.hide_tray_icon"] = "false",
        ["app.hotkey"] = "Alt+C",
        ["app.idle_auto_update"] = "false",
        ["app.image_retention_hours"] = "24",
        ["app.keep_images"] = "false",
        ["app.last_edge_dock"] = "none",
        ["app.light_mode_enabled"] = "false",
        ["app.light_mode_idle_minutes"] = "15",
        ["app.notice_v028_shown"] = "true",
        ["app.persistent_limit"] = "500",
        ["app.persistent_limit_enabled"] = "true",
        ["app.plain_paste_hotkey"] = "Alt+Shift+V",
        ["app.privacy_auto_tag_sensitive"] = "false",
        ["app.privacy_protection_custom_rules"] = "",
        ["app.privacy_protection_kinds"] = "phone,idcard,email,secret",
        ["app.quick_paste_modifier"] = "disabled",
        ["app.rich_text_snapshot_preview"] = "false",
        ["app.search_hotkey"] = "Alt+F",
        ["app.sequential_hotkey"] = "Alt+V",
        ["app.sequential_mode"] = "false",
        ["app.show_app_border"] = "true",
        ["app.silent_start"] = "true",
        ["app.sound_enabled"] = "false",
        ["app.sound_paste_enabled"] = "true",
        ["app.sound_volume"] = "1.0",
        ["app.surface_opacity"] = "50",
        ["app.theme"] = "mica",
        ["app.window_pinned"] = "false",
        ["cloud_sync_api_key"] = "",
        ["cloud_sync_auto"] = "true",
        ["cloud_sync_content_prefs"] = "{\"text\":true,\"image\":true,\"file_path\":true,\"emoji\":true}",
        ["cloud_sync_cursor"] = "0",
        ["cloud_sync_enabled"] = "false",
        ["cloud_sync_interval_sec"] = "120",
        ["cloud_sync_provider"] = "webdav",
        ["cloud_sync_server"] = "",
        ["cloud_sync_settings_applied_at"] = "0",
        ["cloud_sync_snapshot_interval_min"] = "720",
        ["cloud_sync_webdav_base_path"] = "tiez-sync",
        ["cloud_sync_webdav_blob_cache"] = "{}",
        ["cloud_sync_webdav_last_head_rebuild_at"] = "0",
        ["cloud_sync_webdav_last_snapshot_pull_at"] = "0",
        ["cloud_sync_webdav_last_snapshot_push_at"] = "0",
        ["cloud_sync_webdav_local_seq"] = "0",
        ["cloud_sync_webdav_op_cursor_map"] = "{}",
        ["cloud_sync_webdav_password"] = "",
        ["cloud_sync_webdav_url"] = "",
        ["cloud_sync_webdav_username"] = "",
        ["file_server_enabled"] = "false",
        ["file_server_port"] = "28462",
        ["file_transfer_auto_close"] = "false",
        ["file_transfer_auto_copy"] = "false",
        ["mqtt_client_id"] = "",
        ["mqtt_enabled"] = "false",
        ["mqtt_notification_enabled"] = "true",
        ["mqtt_password"] = "",
        ["mqtt_port"] = "443",
        ["mqtt_protocol"] = "wss://",
        ["mqtt_server"] = "",
        ["mqtt_ssl"] = "true",
        ["mqtt_topic"] = "",
        ["mqtt_username"] = "",
        ["mqtt_ws_path"] = "/mqtt",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> RuntimeDefaults = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["app.click_copy_only"] = "false",
        ["app.compact_show_time"] = "false",
        ["app.emoji_panel_enabled"] = "false",
        ["app.hide_unselected_item_actions"] = "false",
        ["app.paste_method"] = "auto",
        ["app.sensitive_mask_email_domain"] = "false",
        ["app.sensitive_mask_prefix_visible"] = "3",
        ["app.sensitive_mask_suffix_visible"] = "3",
        ["app.show_scroll_top_button"] = "true",
        ["app.show_search_box"] = "true",
        ["app.show_source_app_icon"] = "true",
        ["app.split_view"] = "true",
        ["app.tag_manager_enabled"] = "true",
        ["app.use_win_v_shortcut"] = "false",
        ["file_transfer_auto_open"] = "false",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public AppSettings(IEnumerable<KeyValuePair<string, string>>? values = null, IEnumerable<string>? unavailableKeys = null)
    {
        Values = (values ?? []).ToFrozenDictionary(StringComparer.Ordinal);
        UnavailableKeys = (unavailableKeys ?? []).ToFrozenSet(StringComparer.Ordinal);
        Defaults = SeedDefaults(!Values.ContainsKey("app.hotkey")).ToFrozenDictionary(StringComparer.Ordinal);
    }

    public IReadOnlyDictionary<string, string> Values { get; }
    public IReadOnlySet<string> UnavailableKeys { get; }
    private FrozenDictionary<string, string> Defaults { get; }

    public string? Get(string key)
    {
        if (UnavailableKeys.Contains(key))
            return null;
        return Values.GetValueOrDefault(key) ?? Defaults.GetValueOrDefault(key) ?? RuntimeDefaults.GetValueOrDefault(key);
    }

    public bool Enabled(string key) => Get(key) == "true";

    public string? OpenWith(ClipboardContentType type)
    {
        string? chosen = Get("app." + type.ToStorage())?.Trim();
        if (string.IsNullOrEmpty(chosen) && type == ClipboardContentType.Code)
            chosen = Get("app.text")?.Trim();
        return string.IsNullOrEmpty(chosen) ? null : chosen;
    }

    public PasteMethod ConfiguredPasteMethod => Get("app.paste_method") switch
    {
        "ctrl_v" => PasteMethod.CtrlV,
        "ctrl_shift_v" => PasteMethod.CtrlShiftV,
        "shift_insert" => PasteMethod.ShiftInsert,
        "game" or "game_mode" => PasteMethod.GameMode,
        _ => PasteMethod.Auto
    };

    public int Integer(string key, int fallback) =>
        int.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    public static IEnumerable<KeyValuePair<string, string>> SeedDefaults(bool fresh)
    {
        foreach (var setting in Common)
            yield return setting;
        yield return new("app.persistent", fresh ? "true" : "false");
        yield return new("app.arrow_key_selection", fresh ? "true" : "false");
        yield return new("app.move_to_top_after_paste", fresh ? "false" : "true");
        yield return new("app.privacy_protection", fresh ? "false" : "true");
        yield return new("app.follow_mouse", fresh ? "false" : "true");
        if (fresh)
            yield return new(AutostartPendingKey, "true");
    }
}
