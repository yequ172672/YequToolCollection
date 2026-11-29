using System.Text.Json;

namespace YequToolCollection.Features.Clipboard.Core;

public interface ITranslateService
{
    Task<string> TranslateAsync(string text, string targetLanguage = "auto", CancellationToken cancellationToken = default);
}

public interface IClipboardPipelineHistory
{
    Task<long> SaveAsync(ClipboardEntry entry, bool deduplicate = true, CancellationToken cancellationToken = default);
    async Task<CaptureSaveResult> SaveCaptureAsync(ClipboardEntry entry, bool deduplicate, bool enforceLimit,
        CancellationToken cancellationToken = default)
    {
        long id = await SaveAsync(entry, deduplicate, cancellationToken).ConfigureAwait(false);
        int removed = enforceLimit ? await EnforceLimitAsync(cancellationToken).ConfigureAwait(false) : 0;
        return new(id, removed);
    }
    Task<ClipboardEntry?> GetAsync(long id, CancellationToken cancellationToken = default);
    Task<bool> CompletePasteAsync(long id, bool moveToTop, bool deleteAfterPaste, CancellationToken cancellationToken = default);
    Task<int> EnforceLimitAsync(CancellationToken cancellationToken = default);
    Task<int> ExpireImagesAsync(CancellationToken cancellationToken = default);
}

public interface IHistoryStore : IClipboardPipelineHistory
{
    Task EditAsync(long id, ClipboardContentType type, string content, string? html = null,
        bool isExternal = false, CancellationToken cancellationToken = default);
    Task<HistoryPage> QueryAsync(HistoryQuery query, CancellationToken cancellationToken = default);
    Task SetPinnedAsync(long id, bool pinned, CancellationToken cancellationToken = default);
    Task ReorderPinsAsync(IReadOnlyDictionary<long, long> orders, CancellationToken cancellationToken = default);
    Task SetTagsAsync(long id, IReadOnlyList<string> tags, CancellationToken cancellationToken = default);
    Task SetNoteAsync(long id, string note, CancellationToken cancellationToken = default);
    Task RecordUseAsync(long id, bool moveToTop, CancellationToken cancellationToken = default);
    async Task<bool> IClipboardPipelineHistory.CompletePasteAsync(long id, bool moveToTop, bool deleteAfterPaste, CancellationToken cancellationToken)
    {
        if (deleteAfterPaste && await GetAsync(id, cancellationToken).ConfigureAwait(false) is { IsPinned: false, Tags.Count: 0 })
        {
            await DeleteAsync(id, cancellationToken).ConfigureAwait(false);
            return true;
        }
        await RecordUseAsync(id, moveToTop, cancellationToken).ConfigureAwait(false);
        return false;
    }
    Task DeleteAsync(long id, CancellationToken cancellationToken = default);
    Task<int> ClearFilteredAsync(HistoryClearFilter filter, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SavedTag>> GetSavedTagsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TagUsage>> GetTagUsagesAsync(CancellationToken cancellationToken = default);
    Task SaveTagAsync(SavedTag tag, CancellationToken cancellationToken = default);
    Task RenameTagAsync(string oldName, string newName, CancellationToken cancellationToken = default);
    Task MergeTagAsync(string source, string destination, CancellationToken cancellationToken = default) =>
        RenameTagAsync(source, destination, cancellationToken);
    Task DeleteTagAsync(string name, CancellationToken cancellationToken = default);
}

public interface ISettingsStore
{
    Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(IReadOnlyDictionary<string, string> changes, CancellationToken cancellationToken = default);
    Task PatchJsonObjectAsync(string key, IReadOnlyDictionary<string, JsonElement> fields,
        CancellationToken cancellationToken = default);
    Task<bool> ConsumeAutostartPendingAsync(CancellationToken cancellationToken = default);
}

public interface ISecretProtector
{
    string Protect(string literal);
    bool TryUnprotect(string stored, out string literal);
}

public interface IAttachmentStore
{
    Task<string> SaveImageAsync(ReadOnlyMemory<byte> bytes, bool session = false, CancellationToken cancellationToken = default);
    string? ResolveExistingPath(string stored);
}

public interface IClipboardPort
{
    Task<ClipboardSnapshot?> ReadAsync(uint sequence, CancellationToken cancellationToken = default);
    Task<ClipboardSnapshot?> ReadAsync(ClipboardChange change, CancellationToken cancellationToken = default) =>
        ReadAsync(change.Sequence, cancellationToken);
    Task<uint> WriteAsync(ClipboardSnapshot payload, CancellationToken cancellationToken = default);
}

public interface ITransientClipboardPort : IClipboardPort
{
    Task<ITransientClipboardWrite> WriteTransientAsync(ClipboardSnapshot payload, CancellationToken cancellationToken = default);
}

public interface ITransientClipboardWrite
{
    uint Sequence { get; }
    Task RestoreIfCurrentAsync();
}

public interface IPastePayloadResolver
{
    Task<ClipboardSnapshot> ResolveAsync(ClipboardEntry entry, bool plain, CancellationToken cancellationToken = default);
}

public interface IPasteDispatcher
{
    Task<bool> PasteAsync(PasteTarget target, PasteMethod method, CancellationToken cancellationToken = default);
    Task<bool> PasteAsync(PasteTarget target, PasteMethod method, uint sequence, string? text,
        CancellationToken cancellationToken = default) => PasteAsync(target, method, cancellationToken);
}

public enum UiSoundKind { Copy, Paste }

public interface IUiSound
{
    void Play(UiSoundKind kind, AppSettings settings);
}

public interface IClock
{
    long UnixTimeMilliseconds { get; }
}

public sealed class SystemClock : IClock
{
    public long UnixTimeMilliseconds => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
