using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed record WebDavSyncReport(int Uploaded = 0, int Applied = 0, int Unreadable = 0, bool Enabled = true);
public enum WebDavSyncState { Idle, Disabled, Syncing, Succeeded, Failed }
public sealed record WebDavSyncStatus(WebDavSyncState State, WebDavSyncReport? Report = null, Exception? Error = null);

/// <summary>Synchronizes a profile with the Tier WebDAV devices, ops and blobs collections.</summary>
public sealed class WebDavSync(TierStorage storage, HttpClient? client = null, IClock? clock = null)
{
    private const int MaxDocumentSize = 64 * 1024 * 1024;
    internal const int MaxImageSize = 20 * 1024 * 1024;
    private const string ContextKey = "clipboardplus.webdav_context";
    private const string SequenceKey = "cloud_sync_webdav_local_seq";
    private const string OpsKey = "cloud_sync_webdav_op_cursor_map";
    private const string SnapshotsKey = "cloud_sync_webdav_snapshot_cursor_map";
    private const string PushAtKey = "cloud_sync_webdav_last_snapshot_push_at";
    private const string DeviceKey = "cloud_sync_device_id";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HttpClient DefaultClient = new(new SocketsHttpHandler { AllowAutoRedirect = false });
    private readonly SemaphoreSlim cycle = new(1);
    private readonly IClock time = clock ?? new SystemClock();
    private WebDavSyncStatus status = new(WebDavSyncState.Idle);

    public WebDavSyncStatus Status => Volatile.Read(ref status);
    public event Action<WebDavSyncStatus>? StatusChanged;

    public async Task<WebDavSyncReport> SyncOnceAsync(bool forceSnapshot = false, CancellationToken cancellationToken = default)
    {
        await cycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = await storage.Settings.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!settings.Enabled("cloud_sync_enabled"))
            {
                var disabled = new WebDavSyncReport(Enabled: false);
                PublishStatus(new(WebDavSyncState.Disabled, disabled));
                return disabled;
            }
            PublishStatus(new(WebDavSyncState.Syncing));
            using var keys = TierE2eKeys.FromSettings(settings);
            var configuration = Configuration.Read(settings, keys?.Fingerprint ?? "");
            string device = await EnsureDeviceIdAsync(settings, cancellationToken).ConfigureAwait(false);
            var protocol = new Cycle(new(client ?? DefaultClient, configuration.Endpoint, configuration.Username, configuration.Password),
                configuration.Root, keys);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));
            var token = deadline.Token;
            foreach (string path in new[] { protocol.Devices, protocol.Ops, protocol.Blobs, protocol.Settings })
                await protocol.Transport.EnsureCollectionAsync(path, token).ConfigureAwait(false);

            bool sameContext = settings.Get(ContextKey) == configuration.Identity;
            var opCursors = sameContext ? Map(settings, OpsKey) : new();
            var snapshots = sameContext ? Map(settings, SnapshotsKey) : new();
            long sequence = sameContext ? Number(settings, SequenceKey) : 0;
            long previousSnapshot = sameContext ? Number(settings, PushAtKey) : 0;
            var peers = await protocol.Transport.ListAsync(protocol.Devices, "1", token).ConfigureAwait(false);
            var ops = (await protocol.Transport.ListAsync(protocol.Ops, "1", token).ConfigureAwait(false))
                .Select(ParseOperation).OfType<OpFile>().OrderBy(op => op.Sequence).ToArray();
            var inbound = new List<SyncItem>();
            foreach (string file in peers.Where(file => file.EndsWith(".json", StringComparison.Ordinal)))
            {
                string name = file[..^5];
                if (!ValidDevice(name))
                    continue;
                var snapshot = await protocol.ReadAsync<Snapshot>(protocol.Devices + "/" + file, TierE2eKind.Snapshot,
                    token).ConfigureAwait(false);
                if (snapshot is null || snapshot.DeviceId != name || snapshot.Entries is null)
                    continue;
                if (name == device)
                {
                    sequence = Math.Max(sequence, snapshot.LatestOpSeq);
                    previousSnapshot = Math.Max(previousSnapshot, snapshot.UpdatedAt);
                    continue;
                }
                if (snapshot.UpdatedAt <= snapshots.GetValueOrDefault(name))
                    continue;
                var hydrated = await protocol.HydrateAsync(snapshot.Entries, configuration.Preferences, token).ConfigureAwait(false);
                inbound.AddRange(hydrated.Items);
                if (hydrated.Complete)
                {
                    snapshots[name] = snapshot.UpdatedAt;
                    opCursors[name] = Math.Max(opCursors.GetValueOrDefault(name), snapshot.LatestOpSeq);
                }
            }
            var blockedDevices = new HashSet<string>(StringComparer.Ordinal);
            foreach (var op in ops)
            {
                if (op.Device == device)
                {
                    sequence = Math.Max(sequence, op.Sequence);
                    continue;
                }
                if (blockedDevices.Contains(op.Device) || op.Sequence <= opCursors.GetValueOrDefault(op.Device))
                    continue;
                var batch = await protocol.ReadAsync<OpsBatch>(protocol.Ops + "/" + op.Name, TierE2eKind.Ops,
                    token).ConfigureAwait(false);
                if (batch is null || batch.DeviceId != op.Device || batch.Seq != op.Sequence || batch.Entries is null)
                {
                    blockedDevices.Add(op.Device);
                    continue;
                }
                var hydrated = await protocol.HydrateAsync(batch.Entries, configuration.Preferences, token).ConfigureAwait(false);
                if (!hydrated.Complete)
                {
                    blockedDevices.Add(op.Device);
                    continue;
                }
                inbound.AddRange(hydrated.Items);
                opCursors[op.Device] = op.Sequence;
            }

            var local = await storage.History.ReadSyncAsync(configuration.Preferences, token).ConfigureAwait(false);
            var originalDigests = sameContext ? local.Digests : new Dictionary<string, string>();
            var delta = local.Items.Where(item => originalDigests.GetValueOrDefault(item.Key) != item.Digest).ToArray();
            long now = time.UnixTimeMilliseconds;
            bool pushSnapshot = forceSnapshot || !sameContext || previousSnapshot <= 0 ||
                now - previousSnapshot >= Math.Clamp(settings.Integer("cloud_sync_snapshot_interval_min", 720), 1, 10080) * 60_000L;
            var pushed = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var chunk in delta.Chunk(400))
            {
                SyncItem[] portable = await protocol.UploadBlobsAsync(chunk, token).ConfigureAwait(false);
                if (portable.Length == 0)
                    continue;
                sequence = checked(sequence + 1);
                string file = FormattableString.Invariant($"{device}__{sequence:D20}.json");
                await protocol.WriteAsync(protocol.Ops + "/" + file, TierE2eKind.Ops, new OpsBatch(device, sequence, now, portable),
                    token).ConfigureAwait(false);
                var keysWritten = portable.Select(p => p.Key).ToHashSet();
                foreach (var item in chunk.Where(item => keysWritten.Contains(item.Key)))
                    pushed[item.Key] = item.Digest;
            }
            if (pushSnapshot)
            {
                SyncItem[] portable = await protocol.UploadBlobsAsync(local.Items, token).ConfigureAwait(false);
                long stamp = Math.Max(now, previousSnapshot + 1);
                await protocol.WriteAsync(protocol.Devices + "/" + device + ".json", TierE2eKind.Snapshot,
                    new Snapshot(device, stamp, sequence, portable), token).ConfigureAwait(false);
                previousSnapshot = stamp;
                var keyed = local.Items.ToDictionary(item => item.Key);
                foreach (var item in portable)
                    pushed[item.Key] = keyed[item.Key].Digest;
            }
            if (pushSnapshot || delta.Length != 0)
                await protocol.PublishHeadAsync(device, sequence, previousSnapshot, pushSnapshot, token).ConfigureAwait(false);

            var checkpoints = new Dictionary<string, string>
            {
                [ContextKey] = configuration.Identity, [OpsKey] = JsonSerializer.Serialize(opCursors, Json),
                [SnapshotsKey] = JsonSerializer.Serialize(snapshots, Json), [SequenceKey] = sequence.ToString(CultureInfo.InvariantCulture),
                [PushAtKey] = previousSnapshot.ToString(CultureInfo.InvariantCulture), ["cloud_sync_e2e_fingerprint"] = keys?.Fingerprint ?? "",
                ["cloud_sync_cursor"] = now.ToString(CultureInfo.InvariantCulture)
            };
            int applied = await storage.History.ApplySyncAsync(inbound, pushed, checkpoints, resetIndex: !sameContext,
                token).ConfigureAwait(false);
            var report = new WebDavSyncReport(pushed.Count, applied, protocol.Unreadable);
            PublishStatus(new(WebDavSyncState.Succeeded, report));
            return report;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            PublishStatus(new(WebDavSyncState.Idle));
            throw;
        }
        catch (Exception error)
        {
            PublishStatus(new(WebDavSyncState.Failed, Error: error));
            throw;
        }
        finally { cycle.Release(); }
    }

    private void PublishStatus(WebDavSyncStatus value)
    {
        Volatile.Write(ref status, value);
        if (StatusChanged is not { } handlers)
            return;
        foreach (Action<WebDavSyncStatus> handler in handlers.GetInvocationList())
            try { handler(value); }
            catch (Exception error) { System.Diagnostics.Trace.TraceWarning("WebDAV status callback failed: {0}", error.GetType().Name); }
    }

    public async Task RunAutomaticAsync(Action<WebDavSyncReport>? completed = null, Action<Exception>? failed = null,
        CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var settings = await storage.Settings.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (settings.Enabled("cloud_sync_enabled") && settings.Enabled("cloud_sync_auto"))
            {
                try { completed?.Invoke(await SyncOnceAsync(cancellationToken: cancellationToken).ConfigureAwait(false)); }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested) { failed?.Invoke(error); }
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(settings.Integer("cloud_sync_interval_sec", 120), 10, 86400)),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string> EnsureDeviceIdAsync(AppSettings settings, CancellationToken token)
    {
        string? current = settings.Get(DeviceKey);
        if (current is not null && ValidDevice(current))
            return current;
        string id = Guid.NewGuid().ToString("N");
        await storage.Settings.SaveAsync(new Dictionary<string, string> { [DeviceKey] = id }, token).ConfigureAwait(false);
        return id;
    }

    private static bool ValidDevice(string value) => value.Length is > 0 and <= 100 &&
        value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.');
    private static long Number(AppSettings settings, string key) =>
        long.TryParse(settings.Get(key), CultureInfo.InvariantCulture, out long value) ? Math.Max(0, value) : 0;

    private static Dictionary<string, long> Map(AppSettings settings, string key) =>
        settings.Get(key) is { Length: > 0 } value ? JsonSerializer.Deserialize<Dictionary<string, long>>(value, Json) ?? new() : new();

    private static OpFile? ParseOperation(string file)
    {
        if (!file.EndsWith(".json", StringComparison.Ordinal))
            return null;
        int separator = file.LastIndexOf("__", StringComparison.Ordinal);
        return separator > 0 && ValidDevice(file[..separator]) &&
            long.TryParse(file.AsSpan(separator + 2, file.Length - separator - 7), NumberStyles.None,
                CultureInfo.InvariantCulture, out long number) && number > 0 ? new(file, file[..separator], number) : null;
    }

    private sealed record OpFile(string Name, string Device, long Sequence);
    private sealed record Snapshot(string DeviceId, long UpdatedAt, long LatestOpSeq, SyncItem[] Entries);
    private sealed record OpsBatch(string DeviceId, long Seq, long UpdatedAt, SyncItem[] Entries);
    private sealed record Head(long UpdatedAt, Dictionary<string, DeviceHead> Devices);
    private sealed record DeviceHead(long LatestOpSeq = 0, long SnapshotUpdatedAt = 0, long SnapshotOpSeq = 0, long SettingsUpdatedAt = 0);

    internal sealed record Preferences(bool Text = true, bool Image = true, bool FilePath = true, bool Emoji = true)
    {
        internal bool Includes(string kind) => kind switch
        {
            "text" or "url" or "code" or "rich_text" => Text, "image" => Image, "file" or "video" => FilePath, "emoji_sync" => Emoji,
            _ => false
        };
    }

    private sealed record Configuration(Uri Endpoint, string Root, string Username, string Password, Preferences Preferences,
        string Identity)
    {
        internal static Configuration Read(AppSettings settings, string fingerprint)
        {
            string raw = settings.Get("cloud_sync_webdav_url")?.Trim() ?? "";
            if (!Uri.TryCreate(raw.TrimEnd('/') + "/", UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme is not ("https" or "http") || endpoint.UserInfo.Length != 0 ||
                endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
                throw new InvalidOperationException("Configure a valid WebDAV endpoint.");
            if (settings.UnavailableKeys.Contains("cloud_sync_webdav_password"))
                throw new InvalidDataException("The WebDAV password is unavailable.");
            string root = settings.Get("cloud_sync_webdav_base_path")?.Trim().Trim('/') ?? "";
            if (root.Length == 0) root = "tiez-sync";
            if (root.Split('/').Any(part => !WebDavTransport.IsName(part)))
                throw new InvalidDataException("Invalid WebDAV base path.");
            var preferences = JsonSerializer.Deserialize<Preferences>(settings.Get("cloud_sync_content_prefs") ?? "{}", Json) ?? new();
            string user = settings.Get("cloud_sync_webdav_username") ?? "";
            string identity = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { endpoint, root, user, fingerprint, preferences }, Json)));
            return new(endpoint, root, user, settings.Get("cloud_sync_webdav_password") ?? "", preferences, identity);
        }
    }

    private sealed class Cycle(WebDavTransport transport, string root, TierE2eKeys? keys)
    {
        private readonly HashSet<string> writtenBlobs = new(StringComparer.Ordinal);
        public WebDavTransport Transport { get; } = transport;
        public string Devices => root + "/devices";
        public string Ops => root + "/ops";
        public string Blobs => root + "/blobs";
        public string Settings => root + "/settings";
        public int Unreadable { get; private set; }

        public async Task<T?> ReadAsync<T>(string path, TierE2eKind kind, CancellationToken token) where T : class
        {
            var content = await Transport.GetAsync(path, MaxDocumentSize + 32, token).ConfigureAwait(false);
            if (content is null)
                return null;
            byte[]? plain = Open(kind, content.Value.Bytes);
            if (plain is null)
            {
                Unreadable++;
                return null;
            }
            return JsonSerializer.Deserialize<T>(plain, Json);
        }

        public Task WriteAsync<T>(string path, TierE2eKind kind, T item, CancellationToken token)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(item, Json);
            if (bytes.Length > MaxDocumentSize)
                throw new InvalidDataException("The WebDAV sync document exceeds 64 MiB.");
            return Transport.PutAsync(path, keys?.Seal(kind, bytes) ?? bytes,
                keys is null ? "application/json" : "application/octet-stream", token);
        }

        public async Task<SyncItem[]> UploadBlobsAsync(IEnumerable<SyncItem> entries, CancellationToken token)
        {
            var output = new List<SyncItem>();
            foreach (var item in entries)
            {
                token.ThrowIfCancellationRequested();
                var portable = item;
                if (item.DeletedAt == 0)
                {
                    if (item.ContentType == "image")
                    {
                        string? data = ImageDataUrl(item.Content);
                        if (data is null)
                        {
                            Unreadable++;
                            continue;
                        }
                        portable = portable with { Content = "", ContentBlobHash = await UploadBlobAsync("image", data, token).ConfigureAwait(false) };
                    }
                    else if (Utf8.GetByteCount(item.Content) > 12 * 1024)
                        portable = portable with { Content = "", ContentBlobHash = await UploadBlobAsync("content", item.Content, token).ConfigureAwait(false) };
                    if (item.HtmlContent is { } html && Utf8.GetByteCount(html) > 24 * 1024)
                        portable = portable with { HtmlContent = null, HtmlBlobHash = await UploadBlobAsync("html", html, token).ConfigureAwait(false) };
                }
                output.Add(portable);
            }
            return output.ToArray();
        }

        public async Task<(List<SyncItem> Items, bool Complete)> HydrateAsync(SyncItem[] entries, Preferences prefs, CancellationToken token)
        {
            var output = new List<SyncItem>();
            bool complete = true;
            foreach (var item in entries)
            {
                token.ThrowIfCancellationRequested();
                if (item is null || item.Tags is null || item.Tags.Any(tag => tag is null) || !prefs.Includes(item.ContentType) ||
                    TagPolicy.IsSensitive(item.Tags))
                    continue;
                var hydrated = item;
                try
                {
                    if (item.ContentBlobHash is { } blob)
                    {
                        bool image = item.ContentType == "image";
                        byte[] data = await DownloadBlobAsync(image ? "image" : "content", blob, token).ConfigureAwait(false);
                        hydrated = hydrated with { Content = image ? ImageDataFromBlob(data) : Utf8.GetString(data) };
                    }
                    if (item.HtmlBlobHash is { } html)
                        hydrated = hydrated with { HtmlContent = Utf8.GetString(await DownloadBlobAsync("html", html, token).ConfigureAwait(false)) };
                    output.Add(hydrated);
                }
                catch (Exception error) when (error is InvalidDataException or DecoderFallbackException or HttpRequestException)
                {
                    Unreadable++;
                    complete = false;
                }
            }
            return (output, complete);
        }

        private async Task<string> UploadBlobAsync(string kind, string data, CancellationToken token)
        {
            byte[] bytes = Utf8.GetBytes(data);
            if (bytes.Length > MaxDocumentSize)
                throw new InvalidDataException("A WebDAV blob exceeds the size limit.");
            string hash = BlobName(bytes);
            string path = BlobPath(kind, hash);
            if (!writtenBlobs.Add(path))
                return hash;
            await Transport.EnsureCollectionAsync(Blobs + "/" + hash[..2], token).ConfigureAwait(false);
            await Transport.PutAsync(path, keys?.Seal(TierE2eKind.Blob, bytes) ?? bytes,
                "application/octet-stream", token).ConfigureAwait(false);
            return hash;
        }

        private async Task<byte[]> DownloadBlobAsync(string kind, string hash, CancellationToken token)
        {
            if (hash.Length != 64 || hash.Any(ch => !char.IsAsciiHexDigitLower(ch)))
                throw new InvalidDataException("Invalid WebDAV blob name.");
            var packed = await Transport.GetAsync(BlobPath(kind, hash), MaxDocumentSize + 32, token).ConfigureAwait(false);
            byte[]? clear = packed is null ? null : Open(TierE2eKind.Blob, packed.Value.Bytes);
            if (clear is null || BlobName(clear) != hash)
                throw new InvalidDataException("A WebDAV blob could not be authenticated.");
            return clear;
        }

        public async Task PublishHeadAsync(string device, long seq, long snapshotAt, bool snapshot, CancellationToken token)
        {
            string path = root + "/head.json";
            for (int attempt = 0; attempt < 4; attempt++)
            {
                var stored = await Transport.GetAsync(path, MaxDocumentSize, token).ConfigureAwait(false);
                var head = stored is { } value ? JsonSerializer.Deserialize<Head>(value.Bytes, Json) : null;
                var devices = head?.Devices ?? new(StringComparer.Ordinal);
                var old = devices.GetValueOrDefault(device) ?? new();
                devices[device] = old with
                {
                    LatestOpSeq = Math.Max(old.LatestOpSeq, seq),
                    SnapshotUpdatedAt = Math.Max(old.SnapshotUpdatedAt, snapshotAt),
                    SnapshotOpSeq = snapshot ? Math.Max(old.SnapshotOpSeq, seq) : old.SnapshotOpSeq
                };
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Head(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), devices), Json);
                if (await Transport.PutHeadAsync(path, bytes, stored?.Tag, stored is null, token).ConfigureAwait(false))
                    return;
            }
            throw new IOException("The WebDAV sync head changed concurrently.");
        }

        private string BlobName(byte[] bytes) => keys?.BlobName(bytes) ?? Convert.ToHexStringLower(SHA256.HashData(bytes));
        private string BlobPath(string kind, string hash) => $"{Blobs}/{hash[..2]}/{kind}_{hash}.blob";
        private byte[]? Open(TierE2eKind kind, byte[] bytes) =>
            keys is null ? TierE2eKeys.IsSealed(bytes) ? null : bytes : keys.Open(kind, bytes);

        private static string ImageDataFromBlob(byte[] bytes)
        {
            if (bytes.AsSpan().StartsWith("data:image/"u8))
            {
                string url = Utf8.GetString(bytes).Trim();
                return ImageDataUrl(url) ?? throw new InvalidDataException("Invalid WebDAV image blob.");
            }
            return EncodeImage(bytes) ?? throw new InvalidDataException("Invalid WebDAV image blob.");
        }
    }

    internal static string? ImageDataUrl(string value)
    {
        if (value.StartsWith("data:image/", StringComparison.Ordinal))
            return value.Length <= (MaxImageSize + 2) / 3 * 4 + 100 && TierHash.TryImageData(value, out var bytes) ? EncodeImage(bytes) : null;
        if (!Path.IsPathFullyQualified(value))
            return null;
        try
        {
            if (new FileInfo(value).Length is > 0 and <= MaxImageSize)
                return EncodeImage(TierAttachmentStore.ReadImage(value));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        return null;
    }

    private static string? EncodeImage(byte[] bytes) =>
        bytes.Length is > 0 and <= MaxImageSize && ClipboardImages.Extension(bytes) is { } kind
            ? $"data:image/{(kind == "jpg" ? "jpeg" : kind)};base64,{Convert.ToBase64String(bytes)}" : null;

    internal sealed record SyncItem
    {
        public string ContentType { get; init; } = "";
        public string Content { get; init; } = "";
        public long ContentHash { get; init; }
        public long DeletedAt { get; init; }
        public string? HtmlContent { get; init; }
        public string? ContentBlobHash { get; init; }
        public string? HtmlBlobHash { get; init; }
        public string SourceApp { get; init; } = "";
        public long Timestamp { get; init; }
        public long CreatedAt { get; init; }
        public long LastUsedAt { get; init; }
        public long SortAt { get; init; }
        public string Preview { get; init; } = "";
        public bool IsPinned { get; init; }
        public string[] Tags { get; init; } = [];
        public long UseCount { get; init; }
        public long PinnedOrder { get; init; }
        public long TagsUpdatedAt { get; init; }

        [System.Text.Json.Serialization.JsonIgnore]
        internal string Key => FormattableString.Invariant($"{ContentType}:{ContentHash}");

        [System.Text.Json.Serialization.JsonIgnore]
        internal string Digest
        {
            get
            {
                string tags = JsonSerializer.Serialize(Tags, SqliteHistoryStore.TagJsonOptions);
                string pinned = IsPinned ? "true" : "false";
                ulong html = HtmlContent is null ? 0 : TierHash.Text(HtmlContent);
                string meta = FormattableString.Invariant(
                    $"{ContentHash}|{Timestamp}|{CreatedAt}|{LastUsedAt}|{SortAt}|{DeletedAt}|{pinned}|{PinnedOrder}|{UseCount}|{html}|{TierHash.Text(Preview)}|{TierHash.Text(SourceApp)}|{TierHash.Text(tags)}");
                return TierHash.Text(meta).ToString(CultureInfo.InvariantCulture);
            }
        }
    }
}
