using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using YequToolCollection.Features.Clipboard.Core;
using static YequToolCollection.Features.Clipboard.Infrastructure.WebDavSync;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public enum GoogleDriveSyncState { Idle, Syncing, Succeeded, Failed }
public sealed record GoogleDriveSyncReport(int Uploaded = 0, int Applied = 0, int Unreadable = 0);
public sealed record GoogleDriveSyncStatus(GoogleDriveSyncState State, GoogleDriveSyncReport? Report = null, Exception? Error = null);
public sealed class GoogleDriveKeyException(string message) : InvalidOperationException(message);

public sealed class GoogleDriveSync(TierStorage storage, GoogleOAuthClient oauth, HttpClient? client = null)
{
    public const string EnabledKey = "google_drive_sync_enabled";
    private const string ContextKey = "clipboardplus.google_drive_context";
    private const string FilesEndpoint = "https://www.googleapis.com/drive/v3/files";
    private const string UploadEndpoint = "https://www.googleapis.com/upload/drive/v3/files";
    private const string FilePrefix = "clipboardplus-v1-";
    private const string AppProperty = "clipboardplusSync";
    private const string Protocol = "v1";
    private const int MaxDocumentSize = 64 * 1024 * 1024;
    private const int MultipartLimit = 5_000_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly HttpClient DefaultClient = new(new SocketsHttpHandler { AllowAutoRedirect = false });
    private readonly HttpClient http = client ?? DefaultClient;
    private readonly SemaphoreSlim cycle = new(1);
    private GoogleDriveSyncStatus status = new(GoogleDriveSyncState.Idle);

    public GoogleDriveSyncStatus Status => Volatile.Read(ref status);
    public string? SignedInEmail(string? clientId) => oauth.AccountFor(clientId)?.Email;
    public void ResetStatus() => Volatile.Write(ref status, new(GoogleDriveSyncState.Idle));

    public async Task<GoogleDriveSyncReport> SyncOnceAsync(CancellationToken cancellationToken = default)
    {
        await cycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!(await storage.Settings.LoadAsync(cancellationToken).ConfigureAwait(false)).Enabled(EnabledKey))
            {
                ResetStatus();
                return new();
            }
            Volatile.Write(ref status, new(GoogleDriveSyncState.Syncing));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));
            var report = await oauth.WithSessionAsync(SyncAsync, deadline.Token).ConfigureAwait(false);
            Volatile.Write(ref status, new(GoogleDriveSyncState.Succeeded, report));
            return report;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ResetStatus();
            throw;
        }
        catch (Exception error)
        {
            Volatile.Write(ref status, new(GoogleDriveSyncState.Failed, Error: error));
            throw;
        }
        finally { cycle.Release(); }
    }

    private async Task<GoogleDriveSyncReport> SyncAsync(AppSettings settings, GoogleOAuthClient.DriveSession session,
        CancellationToken token)
    {
        if (!settings.Enabled(EnabledKey))
            return new();
        using var keys = TierE2eKeys.FromSettings(settings) ??
            throw new GoogleDriveKeyException("Set a shared end-to-end encryption key before using Google Drive.");
        var prefs = JsonSerializer.Deserialize<Preferences>(settings.Get("cloud_sync_content_prefs") ?? "{}", Json) ?? new();
        string context = keys.BlobName(JsonSerializer.SerializeToUtf8Bytes(new { session.ClientId, session.Subject, prefs }, Json));
        bool initial = settings.Get(ContextKey) != context;
        var local = await storage.History.ReadSyncAsync(prefs, token, googleDrive: true).ConfigureAwait(false);
        var seen = initial ? new Dictionary<string, string>() : local.Digests;
        var committed = new Dictionary<string, string>(StringComparer.Ordinal);
        var incoming = new List<SyncItem>();

        await foreach (var file in ListFilesAsync(session, token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (FileKind(file.Name) is not { } kind || string.IsNullOrEmpty(file.Id) ||
                seen.ContainsKey(FileIndex(file.Id)) || !committed.TryAdd(FileIndex(file.Id), ""))
                continue;
            byte[] packed = await DownloadAsync(session, file.Id, token).ConfigureAwait(false);
            byte[] clear = keys.Open(kind, packed) ??
                throw new GoogleDriveKeyException("An encrypted Drive sync file could not be opened with this key.");
            var entries = JsonSerializer.Deserialize<SyncItem[]>(clear, Json) ??
                throw new InvalidDataException("Invalid Google Drive sync document.");
            incoming.AddRange(entries.Where(item => item?.Tags is not null && item.Tags.All(tag => tag is not null) &&
                prefs.Includes(item.ContentType)));
        }

        var delta = local.Items.Where(item => seen.GetValueOrDefault(item.Key) != item.Digest);
        TierE2eKind outboundKind = initial ? TierE2eKind.Snapshot : TierE2eKind.Ops;
        int uploaded = 0, unreadable = 0;
        foreach (var batch in Batch(delta, () => unreadable++, token))
        {
            string id = await UploadAsync(session, outboundKind, keys.Seal(outboundKind, batch.Document), token)
                .ConfigureAwait(false);
            committed[FileIndex(id)] = "";
            foreach (var item in batch.Items)
                committed[item.Key] = item.Digest;
            uploaded += batch.Items.Count;
        }

        int applied = committed.Count == 0 && !initial ? 0 : await storage.History.ApplySyncAsync(incoming, committed,
            new Dictionary<string, string> { [ContextKey] = context }, resetIndex: initial, token, googleDrive: true)
            .ConfigureAwait(false);
        return new(uploaded, applied, unreadable);
    }

    private static IEnumerable<BatchFile> Batch(IEnumerable<SyncItem> delta, Action unreadable, CancellationToken token)
    {
        var items = new List<SyncItem>();
        using var json = new MemoryStream();
        json.WriteByte((byte)'[');
        foreach (var item in delta)
        {
            token.ThrowIfCancellationRequested();
            var portable = item;
            if (item.DeletedAt == 0 && item.ContentType == "image")
            {
                if (ImageDataUrl(item.Content) is not { } url)
                {
                    unreadable();
                    continue;
                }
                portable = item with { Content = url };
            }
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(portable, Json);
            if (bytes.Length > MaxDocumentSize - 2)
            {
                unreadable();
                continue;
            }
            if (items.Count == 400 || json.Length + bytes.Length + 2 > MaxDocumentSize && items.Count != 0)
            {
                json.WriteByte((byte)']');
                yield return new(json.ToArray(), items);
                items = [];
                json.SetLength(0);
                json.WriteByte((byte)'[');
            }
            if (items.Count != 0)
                json.WriteByte((byte)',');
            json.Write(bytes);
            items.Add(item);
        }
        if (items.Count != 0)
        {
            json.WriteByte((byte)']');
            yield return new(json.ToArray(), items);
        }
    }

    private async IAsyncEnumerable<DriveFile> ListFilesAsync(GoogleOAuthClient.DriveSession session,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        var query = new Dictionary<string, string>
        {
            ["spaces"] = "appDataFolder", ["fields"] = "nextPageToken,files(id,name)", ["pageSize"] = "1000",
            ["q"] = $"trashed = false and appProperties has {{ key='{AppProperty}' and value='{Protocol}' }}"
        };
        do
        {
            using var response = await SendAsync(session, () => new(HttpMethod.Get, FilesEndpoint + "?" +
                GoogleOAuthClient.Query(query)), token).ConfigureAwait(false);
            var page = await response.Content.ReadFromJsonAsync<DrivePage>(cancellationToken: token).ConfigureAwait(false) ??
                throw new InvalidDataException("Invalid Google Drive file list.");
            foreach (var file in page.Files ?? [])
                yield return file;
            if (string.IsNullOrEmpty(page.NextPageToken))
                yield break;
            query["pageToken"] = page.NextPageToken;
        } while (true);
    }

    private async Task<byte[]> DownloadAsync(GoogleOAuthClient.DriveSession session, string id, CancellationToken token)
    {
        const int limit = MaxDocumentSize + 32;
        using var response = await SendAsync(session, () => new(HttpMethod.Get,
            FilesEndpoint + "/" + Uri.EscapeDataString(id) + "?alt=media"), token).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength > limit)
            throw new InvalidDataException("The Google Drive sync document exceeds 64 MiB.");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        byte[] buffer = new byte[65_536];
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (output.Length + read > limit)
                throw new InvalidDataException("The Google Drive sync document exceeds 64 MiB.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private async Task<string> UploadAsync(GoogleOAuthClient.DriveSession session, TierE2eKind kind, byte[] bytes,
        CancellationToken token)
    {
        string type = kind == TierE2eKind.Snapshot ? "snapshot" : "ops";
        string metadata = JsonSerializer.Serialize(new
        {
            name = FilePrefix + type + "-" + Guid.NewGuid().ToString("N"), parents = new[] { "appDataFolder" },
            mimeType = "application/octet-stream", appProperties = new Dictionary<string, string> { [AppProperty] = Protocol }
        });
        using var response = bytes.Length > MultipartLimit
            ? await UploadLargeAsync(session, metadata, bytes, token).ConfigureAwait(false)
            : await SendAsync(session, () =>
        {
            var content = new MultipartContent("related")
                { new StringContent(metadata, Encoding.UTF8, "application/json"), Media(bytes) };
            return new(HttpMethod.Post, UploadEndpoint + "?uploadType=multipart&fields=id") { Content = content };
        }, token).ConfigureAwait(false);
        var file = await response.Content.ReadFromJsonAsync<DriveFile>(cancellationToken: token).ConfigureAwait(false);
        return file?.Id is { Length: > 0 } id ? id : throw new InvalidDataException("Google Drive returned no file ID.");
    }

    private async Task<HttpResponseMessage> UploadLargeAsync(GoogleOAuthClient.DriveSession session, string metadata,
        byte[] bytes, CancellationToken token)
    {
        using var started = await SendAsync(session, () =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, UploadEndpoint + "?uploadType=resumable&fields=id")
                { Content = new StringContent(metadata, Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Upload-Content-Type", "application/octet-stream");
            request.Headers.Add("X-Upload-Content-Length", bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return request;
        }, token).ConfigureAwait(false);
        if (started.Headers.Location is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true } location ||
            location.UserInfo.Length != 0 || location.Host is not ("www.googleapis.com" or "content.googleapis.com"))
            throw new InvalidDataException("Google Drive returned an invalid upload session URL.");
        return await SendAsync(session, () => new(HttpMethod.Put, location) { Content = Media(bytes) }, token)
            .ConfigureAwait(false);
    }

    private static ByteArrayContent Media(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new("application/octet-stream");
        return content;
    }

    private async Task<HttpResponseMessage> SendAsync(GoogleOAuthClient.DriveSession session, Func<HttpRequestMessage> create,
        CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            string access = await session.GetAccessTokenAsync(token, forceRefresh: attempt > 0).ConfigureAwait(false);
            using var request = create();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return response;
            using (response)
            {
                if (response.StatusCode != HttpStatusCode.Unauthorized || attempt != 0)
                    response.EnsureSuccessStatusCode();
            }
        }
    }

    private static string FileIndex(string id) => "file/" + id;
    private static TierE2eKind? FileKind(string? name)
    {
        if (name is null || !name.StartsWith(FilePrefix, StringComparison.Ordinal))
            return null;
        string[] parts = name[FilePrefix.Length..].Split('-', 2);
        if (parts.Length != 2 || !Guid.TryParseExact(parts[1], "N", out _))
            return null;
        return parts[0] switch { "snapshot" => TierE2eKind.Snapshot, "ops" => TierE2eKind.Ops, _ => null };
    }

    private sealed record BatchFile(byte[] Document, List<SyncItem> Items);
    private sealed record DriveFile(string? Id, string? Name);
    private sealed record DrivePage(string? NextPageToken, DriveFile[]? Files);
}
