using System.Diagnostics;
using System.Globalization;
using YequToolCollection.Features.Clipboard.Infrastructure;
using System.Windows.Input;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.App;

public enum SettingKind { Toggle, Choice, Number, Chord, Text, Multiline, Secret, Executable, Folder, Interface, Section, Hidden }
public sealed record SettingChoice(string Value, string Label);
public sealed record SettingDefinition(string Key, string Label, SettingKind Kind, string Default,
    SettingChoice[]? Choices = null, int Min = 0, int Max = 0);

public sealed class SettingField(SettingDefinition definition, string value) : ObservableState
{
    private string value = value;
    public SettingDefinition Definition => definition;
    public string Value
    {
        get => value;
        set
        {
            if (Set(ref this.value, value))
                Notify(nameof(Checked));
        }
    }

    public bool Checked { get => Value == "true"; set => Value = value ? "true" : "false"; }
}

public sealed class SettingsViewModel : ObservableState
{
    public const string Autostart = "clipboardplus.autostart";
    public const string Paused = "clipboardplus.capture_paused";
    public const string Language = "app.language";
    public const string Placement = "clipboardplus.placement";
    public const string Compact = "app.compact_mode";
    public const string Translucency = "clipboardplus.window_translucency";
    public const string SurfaceOpacity = "app.surface_opacity";
    public const string ClickMode = "app.click_paste_mode";
    public const string TranslateTarget = "app.translate_target_lang";
    public const string CopySound = "app.sound_enabled";
    public const string PasteSound = "app.sound_paste_enabled";
    public const string SoundVolume = "app.sound_volume";
    public const string SequentialMode = "app.sequential_mode";
    public const string MqttProtocol = "mqtt_protocol";
    public const string MqttPort = "mqtt_port";
    public const string MqttSsl = "mqtt_ssl";
    public const string E2eKey = "e2e_key";
    public const string QuickModifier = "app.quick_paste_modifier";
    public const string Open = "app.hotkey";
    public const string Plain = "app.plain_paste_hotkey";
    public const string Sequential = "app.sequential_hotkey";
    public const string Search = "app.search_hotkey";
    public static readonly IReadOnlyList<string> Hotkeys = [Open, Plain, Sequential, Search];
    public const string ElevatedAutostart = "clipboardplus.elevated_autostart";
    public const string WinV = "app.use_win_v_shortcut";
    public const string TransientPaste = "clipboardplus.transient_paste";
    public const string ListBorders = "app.show_list_borders";
    public const string HideTray = "app.hide_tray_icon";
    public const string LanInterface = "clipboardplus.lan_interface";
    public const string LanPath = "file_transfer_path";

    internal static readonly (ClipboardContentType Type, string Label)[] ContentTypes =
        [(ClipboardContentType.Text, "Text"), (ClipboardContentType.RichText, "RichText"), (ClipboardContentType.Code, "Code"),
         (ClipboardContentType.Url, "Url"), (ClipboardContentType.Image, "Image"), (ClipboardContentType.Video, "Video"),
         (ClipboardContentType.File, "File")];

    private static readonly IReadOnlyDictionary<string, SettingDefinition[]> Schema =
        new Dictionary<string, SettingDefinition[]>
        {
            ["General"] = [
                Choice(Language, "Language", "en", ("zh", "简体中文"), ("en", "English"), ("tw", "繁體中文")),
                Toggle(Autostart, "Autostart"), Toggle(ElevatedAutostart, "ElevatedAutostart"),
                Toggle("app.silent_start", "Silent", "true"), Toggle(HideTray, "HideTray"),
                Toggle(Paused, "Pause"),
                Toggle(CopySound, "CopySound"), Toggle(PasteSound, "PasteSound", "true"),
                Number(SoundVolume, "SoundVolume", 100, 0, 100),
                Toggle("app.show_search_box", "ShowSearchBox", "true"),
                Toggle("app.show_scroll_top_button", "ShowBackToTop", "true"),
                Toggle("app.emoji_panel_enabled", "EnableEmoji"), Toggle("app.tag_manager_enabled", "EnableTagManager", "true"),
                Toggle("app.arrow_key_selection", "ArrowSelection", "true"),
                Toggle("app.light_mode_enabled", "IdleLightMode"),
                Number("app.light_mode_idle_minutes", "IdleMinutes", 15, 1, 240)],
            ["Clipboard"] = [
                Toggle("app.capture_rich_text", "CaptureRich"), Toggle("app.capture_files", "CaptureFiles"),
                Toggle("app.deduplicate", "Deduplicate", "true"),
                Choice("app.paste_method", "PasteMethod", "auto", ("auto", "Automatic"),
                    ("ctrl_v", "Ctrl+V"), ("shift_insert", "Shift+Insert"), ("ctrl_shift_v", "Ctrl+Shift+V"), ("game", "GamePaste")),
                Choice(ClickMode, "MousePaste", "left_rich",
                    ("left_rich", "LeftRich"), ("left_plain", "LeftPlain"), ("copy", "CopyOnly")),
                Toggle(TransientPaste, "TransientPaste"), Toggle("app.rich_text_snapshot_preview", "RichSnapshot"),
                Toggle("app.move_to_top_after_paste", "MoveTop"), Toggle("app.delete_after_paste", "DeleteAfter"),
                Toggle(SequentialMode, "QueueMode"),
                Choice(TranslateTarget, "TranslateTargetLanguage", "auto", ("auto", "Automatic"),
                    ("zh-CN", "简体中文"), ("en", "English"), ("zh-TW", "繁體中文")),
                Toggle("app.privacy_protection", "PrivacyProtection"),
                Toggle("app.privacy_auto_tag_sensitive", "AutoTagSensitive"),
                Text("app.privacy_protection_kinds", "SensitiveKinds", "phone,idcard,email,secret"),
                Text("app.privacy_protection_custom_rules", "SensitiveRules", kind: SettingKind.Multiline),
                Number("app.sensitive_mask_prefix_visible", "MaskPrefix", 0, 0, 20),
                Number("app.sensitive_mask_suffix_visible", "MaskSuffix", 0, 0, 20),
                Toggle("app.sensitive_mask_email_domain", "MaskEmailDomain"),
                Text("app.cleanup_rules", "GlobalCleanup", kind: SettingKind.Multiline),
                Text("app.app_cleanup_policies", "PerAppRules", "[]", SettingKind.Hidden)],
            ["Hotkeys"] = [
                Chord(Open, "ShowHistory", "Alt+C"), Chord(Plain, "PlainPaste", "Alt+Shift+V"),
                Chord(Sequential, "SequentialPaste", "Alt+V"), Chord(Search, "Search", "Alt+F"),
                Toggle(WinV, "WinVTakeover"),
                Choice(QuickModifier, "QuickPaste", "disabled", ("disabled", "Disabled"), ("ctrl", "Ctrl"),
                    ("alt", "Alt"), ("shift", "Shift"), ("win", "Win"))],
            ["Appearance"] = [
                Choice("app.color_mode", "Theme", "system", ("light", "Light"), ("dark", "Dark"), ("system", "System")),
                Toggle(Translucency, "Translucency"),
                Number(SurfaceOpacity, "Opacity", 50, 20, 100),
                Toggle(Compact, "Compact"), Toggle(ListBorders, "ListBorder", "true"),
                Toggle("app.show_source_app_icon", "SourceIcons", "true"),
                Toggle("app.hide_unselected_item_actions", "HideInactiveActions"),
                Toggle("app.compact_show_time", "CompactTime"), Toggle("app.split_view", "SplitView", "true"),
                Number("app.clipboard_item_font_size", "BodyFontSize", 13, 9, 36),
                Number("app.clipboard_tag_font_size", "TagFontSize", 11, 8, 32),
                Choice(Placement, "Placement", "remembered", ("cursor", "Cursor"), ("remembered", "Remembered"),
                    ("left", "DockLeft"), ("right", "DockRight"))],
            ["DefaultApps"] = ContentTypes.Select(type => Text("app." + type.Type.ToStorage(), type.Label, kind: SettingKind.Executable)).ToArray(),
            ["Data"] = [
                Toggle("app.persistent", "Persistent", "true"), Toggle("app.persistent_limit_enabled", "LimitEnabled", "true"),
                Number("app.persistent_limit", "MaxItems", 500, 1, int.MaxValue),
                Toggle("app.keep_images", "KeepImages"), Number("app.image_retention_hours", "ImageHours", 24, 1, 720)],
            ["SyncTransfer"] = [
                Section("MqttSync"), Toggle("mqtt_enabled", "MqttEnabled"), Text("mqtt_server", "MqttServer"),
                Choice(MqttProtocol, "MqttProtocol", "wss://", ("wss://", "WSS"), ("ws://", "WS"),
                    ("mqtts://", "MQTTS"), ("mqtt://", "MQTT")),
                Number(MqttPort, "Port", 8084, 1, 65535), Toggle(MqttSsl, "MqttSsl", "true"),
                Text("mqtt_ws_path", "MqttPath", "/mqtt"),
                Text("mqtt_topic", "MqttTopic"), Text("mqtt_client_id", "MqttClientId"),
                Text("mqtt_username", "Username", kind: SettingKind.Secret),
                Text("mqtt_password", "Password", kind: SettingKind.Secret),
                Toggle("mqtt_notification_enabled", "MqttNotify", "true"),
                Section("WebDav"), Toggle("cloud_sync_enabled", "WebDavEnabled"),
                Toggle("cloud_sync_auto", "SyncAutomatic", "true"), Number("cloud_sync_interval_sec", "SyncInterval", 120, 10, 86400),
                Text("cloud_sync_webdav_url", "WebDavUrl"), Text("cloud_sync_webdav_base_path", "WebDavBasePath", "tiez-sync"),
                Text("cloud_sync_webdav_username", "Username"), Text("cloud_sync_webdav_password", "Password", kind: SettingKind.Secret),
                Text(E2eKey, "E2eKey", kind: SettingKind.Secret),
                Section("GoogleDriveSync"), Toggle(GoogleDriveSync.EnabledKey, "GoogleDriveEnabled"),
                Text(GoogleOAuthClient.ClientIdKey, "GoogleClientId"),
                Text(GoogleOAuthClient.ClientSecretKey, "GoogleClientSecret", kind: SettingKind.Secret),
                Section("LanTransfer"), Toggle("file_server_enabled", "LanEnabled"),
                Number("file_server_port", "Port", 28462, 1, 65535),
                Text(LanInterface, "LanInterface", kind: SettingKind.Interface),
                Text(LanPath, "LanSavePath", kind: SettingKind.Folder)],

        };


    private readonly ISettingsStore store;
    private readonly Func<IReadOnlyDictionary<string, string>, Task<Func<Task>>> applyRuntime;
    private readonly Dictionary<string, string> committed;
    private string? error;
    private string? errorField;
    private bool busy;
    private bool updatingFields;

    public SettingsViewModel(ISettingsStore store, AppSettings settings, bool autostart,
        Func<IReadOnlyDictionary<string, string>, Task<Func<Task>>> applyRuntime)
        : this(store, settings, autostart, false, applyRuntime) { }

    public SettingsViewModel(ISettingsStore store, AppSettings settings, bool autostart, bool elevated,
        Func<IReadOnlyDictionary<string, string>, Task<Func<Task>>> applyRuntime)
    {
        this.store = store;
        this.applyRuntime = applyRuntime;
        Groups = Schema.ToDictionary(group => group.Key, group => group.Value.Select(field =>
            new SettingField(field, InitialValue(field, settings, autostart, elevated))).ToArray());
        committed = Fields.ToDictionary(field => field.Definition.Key, field => field.Value);
        Field(ElevatedAutostart).PropertyChanged += (_, args) =>
        {
            if (!updatingFields && args.PropertyName == nameof(SettingField.Checked))
                Field(Autostart).Checked = !Field(ElevatedAutostart).Checked;
        };
        Field(MqttProtocol).PropertyChanged += (_, args) =>
        {
            if (!updatingFields && args.PropertyName == nameof(SettingField.Value))
            {
                string protocol = Field(MqttProtocol).Value;
                Field(MqttPort).Value = DefaultMqttPort(protocol);
                Field(MqttSsl).Checked = UsesMqttTls(protocol);
            }
        };
    }

    internal static string DefaultMqttPort(string protocol) => protocol switch
    {
        "mqtts://" => "8883", "ws://" => "8083", "wss://" => "8084", _ => "1883"
    };

    private static bool UsesMqttTls(string protocol) => protocol is "mqtts://" or "wss://";

    public IReadOnlyDictionary<string, SettingField[]> Groups { get; }
    private IEnumerable<SettingField> Fields => Groups.Values.SelectMany(group => group).Where(item => item.Definition.Kind != SettingKind.Section);
    internal SettingField Field(string key) => Fields.Single(field => field.Definition.Key == key);
    public string? Error { get => error; private set => Set(ref error, value); }
    public string? ErrorField { get => errorField; private set => Set(ref errorField, value); }
    public bool IsBusy { get => busy; private set => Set(ref busy, value); }

    public async Task<bool> ApplyAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsBusy)
            return false;
        Error = ErrorField = null;
        var changes = new Dictionary<string, string>();
        foreach (var field in Fields)
        {
            if (field.Value == committed[field.Definition.Key])
                continue;
            if (!Normalize(field, out var normalized))
                return Fail("InvalidValue", field.Definition.Key);
            changes[field.Definition.Key] = field.Definition.Key == SoundVolume
                ? (int.Parse(normalized, CultureInfo.InvariantCulture) / 100d).ToString(CultureInfo.InvariantCulture) : normalized;
        }
        if (changes.Count == 0)
            return true;

        if (InvalidSyncField(changes) is { } invalidSyncField)
            return Fail("InvalidValue", invalidSyncField);

        if (SettingsEffects.AffectsHotkeys(changes))
        {
            var proposed = new AppSettings(committed.Where(pair => !changes.ContainsKey(pair.Key)).Concat(changes));
            var chords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in SettingsEffects.DesiredHotkeys(proposed))
            {
                if (TryNormalizeChord(value, out var chord) && !chords.Add(chord))
                    return Fail("HotkeyConflict", key);
            }
        }

        IsBusy = true;
        Func<Task>? rollback = null;
        try
        {
            rollback = await applyRuntime(changes);
            var persisted = changes.Where(change => change.Key is not (Autostart or ElevatedAutostart)).ToDictionary();
            if (changes.TryGetValue(MqttProtocol, out string? protocol))
                persisted[MqttSsl] = UsesMqttTls(protocol) ? "true" : "false";
            if (persisted.TryGetValue(ListBorders, out string? borders))
                persisted["app.show_app_border"] = borders;
            if (persisted.TryGetValue(ClickMode, out string? mode))
                persisted["app.click_copy_only"] = mode == "copy" ? "true" : "false";
            if (persisted.TryGetValue(Placement, out string? placement))
            {
                persisted["app.follow_mouse"] = placement == "cursor" ? "true" : "false";
                persisted["app.edge_docking"] = placement is "left" or "right" ? "true" : "false";
                persisted["app.last_edge_dock"] = placement is "left" or "right" ? placement : "none";
            }
            if (persisted.Count != 0)
                await store.SaveAsync(persisted, cancellationToken);
            foreach (var field in Fields)
            {
                if (changes.TryGetValue(field.Definition.Key, out string? value))
                    field.Value = committed[field.Definition.Key] = field.Definition.Key == SoundVolume ? VolumePercent(value) : value;
            }
            return true;
        }
        catch (Exception ex)
        {
            try
            {
                if (rollback is not null)
                    await rollback();
            }
            catch (Exception rollbackError)
            {
                Trace.TraceError("Settings rollback failed: {0}", rollbackError.GetType().Name);
                return Fail("RollbackError");
            }
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                throw;
            Trace.TraceError("Settings apply failed: {0}", ex.GetType().Name);
            return ex is SettingsApplyException known ? Fail(known.Message, known.Field) : Fail("SettingsError");
        }
        finally { IsBusy = false; }
    }

    internal void SyncExternal(string key, string value)
    {
        var field = Fields.Single(item => item.Definition.Key == key);
        field.Value = committed[key] = value;
    }

    public void Revert()
    {
        Error = ErrorField = null;
        updatingFields = true;
        try
        {
            foreach (var field in Fields)
                field.Value = committed[field.Definition.Key];
        }
        finally { updatingFields = false; }
    }

    private bool Fail(string errorKey, string? field = null)
    {
        Revert();
        ErrorField = Fields.FirstOrDefault(item => item.Definition.Key == field)?.Definition.Label;
        Error = errorKey;
        return false;
    }

    internal static string InitialPlacement(AppSettings settings) =>
        settings.Get(Placement) ?? (settings.Enabled("app.edge_docking")
            ? settings.Get("app.last_edge_dock") == "left" ? "left" : "right"
            : settings.Enabled("app.follow_mouse") ? "cursor" : "remembered");

    private static string InitialValue(SettingDefinition field, AppSettings settings, bool autostart, bool elevated)
    {
        string value = field.Key switch
        {
            Autostart => autostart ? "true" : "false",
            ElevatedAutostart => elevated ? "true" : "false",
            SoundVolume => VolumePercent(settings.Get(field.Key)),
            "app.paste_method" when settings.Get(field.Key) == "game_mode" => "game",
            MqttProtocol => ReadMqttProtocol(settings),
            MqttPort => settings.Get(MqttPort) ?? DefaultMqttPort(ReadMqttProtocol(settings)),
            MqttSsl => UsesMqttTls(ReadMqttProtocol(settings)) ? "true" : "false",
            Placement => InitialPlacement(settings),
            ListBorders => settings.Get(ListBorders) ?? settings.Get("app.show_app_border") ?? field.Default,
            Language => settings.Get(Language) ?? Presentation.WindowsLanguage,
            ClickMode when settings.Enabled("app.click_copy_only") => "copy",
            _ => settings.Get(field.Key) ?? field.Default
        };
        return field.Choices is null || field.Choices.Any(choice => choice.Value == value) ? value : field.Default;
    }

    private static string ReadMqttProtocol(AppSettings settings) =>
        (settings.Get(MqttProtocol) ?? "wss://").Trim().TrimEnd(':', '/').ToLowerInvariant() + "://";

    private string? InvalidSyncField(IReadOnlyDictionary<string, string> changes)
    {
        string Proposed(string key) => changes.GetValueOrDefault(key, committed[key]);

        // Validate only the connection being edited so unrelated preferences
        // can still be saved when an imported connection needs repair.
        if (changes.Keys.Any(key => key.StartsWith("mqtt_", StringComparison.Ordinal)) && Proposed("mqtt_enabled") == "true")
        {
            string server = Proposed("mqtt_server");
            if (!Uri.TryCreate(server.Contains("://", StringComparison.Ordinal) ? server : "mqtt://" + server,
                    UriKind.Absolute, out var broker) || broker.Host.Length == 0 || broker.UserInfo.Length != 0)
                return "mqtt_server";
            string path = Proposed("mqtt_ws_path");
            if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
                return "mqtt_ws_path";
            if (Proposed("mqtt_topic").IndexOfAny(['+', '#', '\0']) >= 0)
                return "mqtt_topic";
        }

        if (changes.Keys.Any(key => key.StartsWith("cloud_sync_", StringComparison.Ordinal)) &&
            Proposed("cloud_sync_enabled") == "true" &&
            (!Uri.TryCreate(Proposed("cloud_sync_webdav_url").TrimEnd('/') + "/", UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme is not ("https" or "http") || endpoint.UserInfo.Length != 0 ||
                endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0))
            return "cloud_sync_webdav_url";

        return null;
    }

    private static bool Normalize(SettingField field, out string value)
    {
        var def = field.Definition;
        value = field.Value.Trim();
        switch (def.Kind)
        {
            case SettingKind.Chord:
                return TryNormalizeChord(value, out value);
            case SettingKind.Number:
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ||
                    number < def.Min || number > def.Max)
                    return false;
                value = number.ToString(CultureInfo.InvariantCulture);
                return true;
            case SettingKind.Toggle:
                return value is "true" or "false";
            case SettingKind.Choice:
                string choice = value;
                return def.Choices!.Any(option => option.Value == choice);
            case SettingKind.Secret when def.Key == "e2e_key":
                using (var key = TierE2eKeys.Parse(value))
                    return value.Length == 0 || key is not null;
            case SettingKind.Secret:
            case SettingKind.Hidden:
            case SettingKind.Multiline:
                value = field.Value;
                return true;
            default:
                return true;
        }
    }

    public static bool TryNormalizeChord(string input, out string normalized)
    {
        normalized = "";
        input = input.Trim();
        if (input.Length == 0)
            return true;
        var parts = input.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
            return false;
        var modifiers = new HashSet<string>();
        foreach (string part in parts[..^1])
        {
            string modifier = part.ToUpperInvariant() switch
            {
                "CTRL" or "CONTROL" => "Ctrl",
                "ALT" => "Alt",
                "SHIFT" => "Shift",
                "WIN" or "WINDOWS" or "SUPER" => "Win",
                _ => ""
            };
            if (modifier.Length == 0 || !modifiers.Add(modifier))
                return false;
        }

        string tail = parts[^1];
        if (tail.Length == 1 && char.IsAsciiLetterOrDigit(tail[0]))
            tail = tail.ToUpperInvariant();
        else
        {
            if (tail.Length == 0 || !char.IsAsciiLetter(tail[0]) ||
                !Enum.TryParse<Key>(tail, true, out var key) || !Enum.IsDefined(key) ||
                key is Key.None or Key.F12 or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
                    or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin ||
                KeyInterop.VirtualKeyFromKey(key) is <= 0 or >= 255)
                return false;
            tail = key.ToString();
        }
        normalized = string.Join('+', new[] { "Ctrl", "Alt", "Shift", "Win" }.Where(modifiers.Contains).Append(tail));
        return true;
    }

    internal static bool HostOwned(string key) => key is Autostart or ElevatedAutostart or Language or HideTray or
        "app.color_mode" or "app.silent_start";

    internal void ResetDefaults()
    {
        updatingFields = true;
        try
        {
            foreach (var field in Fields.Where(field => !HostOwned(field.Definition.Key)))
                field.Value = field.Definition.Default;
        }
        finally { updatingFields = false; }
    }

    private static string VolumePercent(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double volume) && double.IsFinite(volume)
            ? Math.Round(Math.Clamp(volume, 0d, 1d) * 100).ToString(CultureInfo.InvariantCulture) : "100";

    private static SettingDefinition Text(string key, string label, string value = "", SettingKind kind = SettingKind.Text) =>
        new(key, label, kind, value);

    private static SettingDefinition Number(string key, string label, int value, int min, int max) =>
        new(key, label, SettingKind.Number, value.ToString(CultureInfo.InvariantCulture), Min: min, Max: max);

    private static SettingDefinition Section(string label) => new("", label, SettingKind.Section, "");

    private static SettingDefinition Toggle(string key, string label, string value = "false") =>
        new(key, label, SettingKind.Toggle, value);
    private static SettingDefinition Chord(string key, string label, string value) =>
        new(key, label, SettingKind.Chord, value);
    private static SettingDefinition Choice(string key, string label, string value, params (string Value, string Label)[] options) =>
        new(key, label, SettingKind.Choice, value, options.Select(option => new SettingChoice(option.Value, option.Label)).ToArray());
}

internal sealed class SettingsApplyException(string error, string? field = null) : Exception(error)
{
    public string? Field { get; } = field;
}
