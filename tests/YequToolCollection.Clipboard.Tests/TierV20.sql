CREATE TABLE schema_migrations (
    version INTEGER PRIMARY KEY,
    applied_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP
);
CREATE TABLE clipboard_history (
    id INTEGER PRIMARY KEY,
    content_type TEXT NOT NULL,
    content TEXT NOT NULL,
    source_app TEXT NOT NULL,
    timestamp INTEGER NOT NULL,
    preview TEXT NOT NULL,
    is_pinned INTEGER NOT NULL DEFAULT 0,
    tags TEXT NOT NULL DEFAULT '[]',
    use_count INTEGER NOT NULL DEFAULT 0,
    pinned_order INTEGER NOT NULL DEFAULT 0,
    content_hash INTEGER NOT NULL DEFAULT 0,
    html_content TEXT,
    is_external INTEGER NOT NULL DEFAULT 0,
    source_app_path TEXT,
    note TEXT NOT NULL DEFAULT '',
    item_hotkey TEXT NOT NULL DEFAULT '',
    item_hotkey_global INTEGER NOT NULL DEFAULT 0,
    last_used_at INTEGER NOT NULL DEFAULT 0,
    move_to_group_hotkey TEXT NOT NULL DEFAULT '',
    move_to_group_hotkey_global INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL DEFAULT 0,
    sort_at INTEGER NOT NULL DEFAULT 0,
    tags_updated_at INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
CREATE TABLE saved_tags (name TEXT PRIMARY KEY, color TEXT);
CREATE TABLE entry_tags (
    entry_id INTEGER NOT NULL, tag TEXT NOT NULL, PRIMARY KEY (entry_id, tag)
);
CREATE TABLE cloud_sync_tombstones (
    content_type TEXT NOT NULL, content_hash INTEGER NOT NULL,
    deleted_at INTEGER NOT NULL, PRIMARY KEY (content_type, content_hash)
);
CREATE TABLE cloud_sync_local_index (sync_key TEXT PRIMARY KEY, digest TEXT NOT NULL);

CREATE INDEX idx_clipboard_history_pinned_order_time ON clipboard_history(is_pinned,pinned_order,timestamp);
CREATE INDEX idx_clipboard_history_type_hash ON clipboard_history(content_type,content_hash);
CREATE INDEX idx_clipboard_history_timestamp ON clipboard_history(timestamp);
CREATE INDEX idx_entry_tags_tag ON entry_tags(tag);
CREATE INDEX idx_entry_tags_entry ON entry_tags(entry_id);
CREATE INDEX idx_cloud_sync_tombstones_deleted_at ON cloud_sync_tombstones(deleted_at);
CREATE INDEX idx_clipboard_history_list_order ON clipboard_history(is_pinned DESC,pinned_order DESC,timestamp DESC,id DESC);
CREATE INDEX idx_clipboard_history_type_list_order ON clipboard_history(content_type,is_pinned DESC,pinned_order DESC,timestamp DESC,id DESC);
CREATE INDEX idx_clipboard_history_last_used_at ON clipboard_history(last_used_at DESC);
CREATE INDEX idx_clipboard_history_item_hotkey ON clipboard_history(item_hotkey) WHERE item_hotkey <> '';
CREATE INDEX idx_clipboard_history_sort_order ON clipboard_history(is_pinned DESC,pinned_order DESC,sort_at DESC,id DESC);
CREATE INDEX idx_clipboard_history_type_sort_order ON clipboard_history(content_type,is_pinned DESC,pinned_order DESC,sort_at DESC,id DESC);
CREATE INDEX idx_clipboard_history_recent ON clipboard_history(sort_at DESC,id DESC);
