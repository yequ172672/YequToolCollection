using HotkeyChord = YequToolCollection.Contracts.Ipc.HotkeyChord;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed partial class SqliteHistoryStore
{
    public Task<IReadOnlyList<ItemShortcut>> GetItemShortcutsAsync(CancellationToken cancellationToken = default) =>
        storage.ReadAsync<IReadOnlyList<ItemShortcut>>(tx =>
        {
            var result = new List<ItemShortcut>();
            using var command = tx.Command("""
                SELECT id,item_hotkey,item_hotkey_global,move_to_group_hotkey,move_to_group_hotkey_global,tags
                FROM clipboard_history WHERE item_hotkey<>'' OR move_to_group_hotkey<>'' ORDER BY sort_at DESC,id DESC
                """);
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                long id = rows.GetInt64(0);
                if (rows.GetString(1) is { Length: > 0 } paste)
                    result.Add(new(id, paste, rows.GetInt64(2) != 0, ItemShortcutAction.Paste));
                if (rows.GetString(3) is { Length: > 0 } group)
                {
                    // Ditto stores the group shortcut on the imported clip. Its first ordinary
                    // category supplies the destination without treating a protection tag as a group.
                    string? tag = TagPolicy.ReadJson(rows.GetString(5)).FirstOrDefault(tag => !TagPolicy.IsSensitive([tag]));
                    if (tag is not null)
                        result.Add(new(id, group, rows.GetInt64(4) != 0, ItemShortcutAction.MoveToGroup, tag));
                }
            }
            return result;
        }, cancellationToken);

    public Task SetItemShortcutsAsync(long id, string item, bool globalItem, string moveToGroup, bool globalMoveToGroup,
        CancellationToken cancellationToken = default)
    {
        item = item.Trim();
        moveToGroup = moveToGroup.Trim();
        Validate(item);
        Validate(moveToGroup);
        return Mutate((tx, _) =>
        {
            Require(tx, id);
            tx.Execute("""
                UPDATE clipboard_history SET item_hotkey=$item,item_hotkey_global=$globalItem,
                  move_to_group_hotkey=$move,move_to_group_hotkey_global=$globalMove WHERE id=$id
                """, ("$id", id), ("$item", item), ("$globalItem", item.Length != 0 && globalItem),
                ("$move", moveToGroup), ("$globalMove", moveToGroup.Length != 0 && globalMoveToGroup));
            return true;
        }, cancellationToken);

        static void Validate(string chord)
        {
            if (chord.Length != 0 && !HotkeyChord.TryParse(chord, out _, out _))
                throw new ArgumentException("Invalid clipboard item shortcut.");
        }
    }

    public Task<bool> MoveToGroupAsync(long id, string destination, string? source = null,
        CancellationToken cancellationToken = default)
    {
        string tag = TagName(destination).Trim();
        if (TagPolicy.IsSensitive([tag]))
            throw new ArgumentException("Choose an ordinary category for the group shortcut.", nameof(destination));
        return Mutate((tx, _) =>
        {
            var row = Find(tx, id);
            if (row is null)
                return false;
            tx.Execute("INSERT OR IGNORE INTO saved_tags(name,color) VALUES($tag,NULL)", ("$tag", tag));
            string[] tags = TagPolicy.Normalize(row.Value.Tags.Where(existing => existing != source || TagPolicy.IsSensitive([existing])).Append(tag));
            if (!tags.SequenceEqual(row.Value.Tags))
                ReplaceTags(tx, row, tags);
            return true;
        }, cancellationToken);
    }
}
