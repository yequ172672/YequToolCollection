using System.Net;
using System.Net.Http;
using System.Text;
using System.Xml.Linq;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class WebDavSyncTests
{
    internal const string Key = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8";

    [Fact]
    public void E2E_matches_Tier_wire_vectors_and_binds_purpose_and_key()
    {
        using var keys = TierE2eKeys.Parse(Key)!;
        Assert.Equal("630D-CD29", keys.Fingerprint);
        Assert.Equal("b91001f940c067a8658ea440653e662976cc302d43d2d20426903f32fbdefd65", keys.BlobName("hello"u8));
        byte[] snapshot = keys.Seal(TierE2eKind.Snapshot, """{"hello":1}"""u8, Enumerable.Repeat((byte)7, 12).ToArray());
        Assert.Equal("545a4531070707070707070707070707dc4695fd4174557c625f7db3184af24a0b750b0879bca117e59877",
            Convert.ToHexStringLower(snapshot));
        Assert.Equal("""{"hello":1}""", Encoding.UTF8.GetString(keys.Open(TierE2eKind.Snapshot, snapshot)!));
        Assert.Null(keys.Open(TierE2eKind.Ops, snapshot));
        using var other = TierE2eKeys.Parse(TierE2eKeys.GenerateKey())!;
        Assert.Null(other.Open(TierE2eKind.Snapshot, snapshot));
        snapshot[^1] ^= 1;
        Assert.Null(keys.Open(TierE2eKind.Snapshot, snapshot));
        Assert.Null(TierE2eKeys.Parse("invalid"));
    }

    [Fact]
    public async Task E2E_key_helpers_rotate_and_disable_the_profile_key_and_report_its_fingerprint()
    {
        using var fixture = new TestProfile();
        await using var storage = await fixture.Open(portable: false);
        Assert.Null(await TierE2eKeys.ReadFingerprintAsync(storage.Settings));
        await storage.Settings.SaveAsync(new Dictionary<string, string> { [TierE2eKeys.SettingKey] = Key });
        Assert.Equal("630D-CD29", await TierE2eKeys.ReadFingerprintAsync(storage.Settings));
        string rotated = await TierE2eKeys.RotateAsync(storage.Settings);
        Assert.NotEqual(Key, rotated);
        Assert.Equal(TierE2eKeys.GetFingerprint(rotated), await TierE2eKeys.ReadFingerprintAsync(storage.Settings));
        Assert.StartsWith("enc1:", fixture.Scalar<string>("SELECT value FROM settings WHERE key='e2e_key'"));
        await TierE2eKeys.DisableAsync(storage.Settings);
        Assert.Null(await TierE2eKeys.ReadFingerprintAsync(storage.Settings));
        Assert.Equal("", fixture.Scalar<string>("SELECT value FROM settings WHERE key='e2e_key'"));

        fixture.Execute("UPDATE settings SET value='enc1:unreadable' WHERE key='e2e_key'");
        await Assert.ThrowsAsync<InvalidDataException>(() => TierE2eKeys.ReadFingerprintAsync(storage.Settings));
        await Assert.ThrowsAsync<InvalidDataException>(() => TierE2eKeys.RotateAsync(storage.Settings));
        await Assert.ThrowsAsync<InvalidDataException>(() => TierE2eKeys.DisableAsync(storage.Settings));
        Assert.Equal("enc1:unreadable", fixture.Scalar<string>("SELECT value FROM settings WHERE key='e2e_key'"));
    }

    [Fact]
    public async Task WebDAV_reports_disabled_syncing_failure_and_success_through_one_status_callback()
    {
        using var fixture = new TestProfile();
        await using var storage = await fixture.Open();
        var server = new DavFixture();
        bool fail = true;
        using var http = new HttpClient(new FixtureHttp((request, token) => fail
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden))
            : server.SendAsync(request, token)));
        var sync = new WebDavSync(storage, http);
        var statuses = new List<WebDavSyncStatus>();
        sync.StatusChanged += _ => throw new InvalidOperationException("A failing observer must not interrupt sync.");
        sync.StatusChanged += statuses.Add;
        Assert.Equal(WebDavSyncState.Idle, sync.Status.State);
        Assert.False((await sync.SyncOnceAsync()).Enabled);
        Assert.Equal(WebDavSyncState.Disabled, sync.Status.State);
        await Configure(storage, Key);
        Exception error = await Assert.ThrowsAsync<HttpRequestException>(() => sync.SyncOnceAsync());
        Assert.Same(error, sync.Status.Error);
        fail = false;
        WebDavSyncReport report = await sync.SyncOnceAsync();
        Assert.Same(report, sync.Status.Report);
        Assert.Equal([WebDavSyncState.Disabled, WebDavSyncState.Syncing, WebDavSyncState.Failed,
            WebDavSyncState.Syncing, WebDavSyncState.Succeeded], statuses.Select(status => status.State));
    }

    [Fact]
    public async Task WebDAV_transfers_encrypted_blobs_and_applies_incremental_delete_and_readd()
    {
        using var a = new TestProfile();
        using var b = new TestProfile();
        using var c = new TestProfile();
        await using var source = await a.Open();
        await using var peer = await b.Open();
        await using var wrongKey = await c.Open();
        await Configure(source, Key);
        await Configure(peer, Key);
        await Configure(wrongKey, TierE2eKeys.GenerateKey());
        var server = new DavFixture();
        using var http = new HttpClient(new FixtureHttp(server.SendAsync));
        var sender = new WebDavSync(source, http, a.Clock);
        var receiver = new WebDavSync(peer, http, b.Clock);
        string content = new string('x', 13000) + "-fixture";
        long id = await source.History.SaveAsync(new() { Content = content, Tags = ["work"] });
        await source.History.SaveAsync(new() { Content = "never-synced", Tags = ["sensitive"] });
        byte[] gif = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");
        await source.History.SaveAsync(new()
        {
            ContentType = ClipboardContentType.Image, Content = "data:image/gif;base64," + Convert.ToBase64String(gif)
        });

        Assert.Equal(2, (await sender.SyncOnceAsync()).Uploaded);
        var docs = server.Files.Where(pair => !pair.Key.EndsWith("/head.json", StringComparison.Ordinal)).ToArray();
        Assert.Contains(docs, pair => pair.Key.Contains("/blobs/", StringComparison.Ordinal));
        Assert.All(docs, pair => Assert.True(TierE2eKeys.IsSealed(pair.Value)));
        Assert.Equal(0, (await sender.SyncOnceAsync()).Uploaded);
        Assert.Equal(2, (await receiver.SyncOnceAsync()).Applied);
        var received = (await peer.History.QueryAsync(new(IncludePayload: true))).Entries;
        Assert.Equal(content, Assert.Single(received, item => item.ContentType == ClipboardContentType.Text).Content);
        var image = Assert.Single(received, item => item.ContentType == ClipboardContentType.Image);
        Assert.Equal(gif, await File.ReadAllBytesAsync(image.Content));
        Assert.Equal(2, received.Count);
        Assert.True((await new WebDavSync(wrongKey, http, c.Clock).SyncOnceAsync()).Unreadable > 0);
        Assert.Empty((await wrongKey.History.QueryAsync(new())).Entries);

        a.Clock.UnixTimeMilliseconds += 1000;
        await source.History.DeleteAsync(id);
        await sender.SyncOnceAsync();
        Assert.Equal(1, (await receiver.SyncOnceAsync()).Applied);
        Assert.Empty((await peer.History.QueryAsync(new(ContentType: ClipboardContentType.Text))).Entries);

        a.Clock.UnixTimeMilliseconds += 1000;
        await source.History.SaveAsync(new() { Content = content });
        await sender.SyncOnceAsync();
        await receiver.SyncOnceAsync();
        Assert.Equal(content, Assert.Single((await peer.History.QueryAsync(
            new(ContentType: ClipboardContentType.Text, IncludePayload: true))).Entries).Content);
    }

    [Fact]
    public async Task WebDAV_failed_publication_leaves_local_checkpoints_retryable()
    {
        using var fixture = new TestProfile();
        await using var storage = await fixture.Open();
        var server = new DavFixture { RejectHead = true, RejectMove = true };
        using var http = new HttpClient(new FixtureHttp(server.SendAsync));
        var sync = new WebDavSync(storage, http, fixture.Clock);
        Assert.False((await sync.SyncOnceAsync()).Enabled);
        await Configure(storage, "");
        await storage.History.SaveAsync(new() { Content = "retry" });
        await Assert.ThrowsAsync<HttpRequestException>(() => sync.SyncOnceAsync());
        Assert.Equal(0L, fixture.Scalar<long>("SELECT count(*) FROM cloud_sync_local_index"));
        Assert.Equal("0", (await storage.Settings.LoadAsync()).Get("cloud_sync_cursor"));
        server.RejectHead = false;
        Assert.Equal(1, (await sync.SyncOnceAsync()).Uploaded);
        Assert.Equal(0, (await sync.SyncOnceAsync()).Uploaded);
        Assert.DoesNotContain(server.Files.Keys, path => path.Contains(".uploading.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WebDAV_retries_an_unreadable_earlier_batch_before_advancing_that_devices_cursor()
    {
        using var a = new TestProfile();
        using var b = new TestProfile();
        await using var source = await a.Open();
        await using var peer = await b.Open();
        await Configure(source, Key);
        await Configure(peer, Key);
        var server = new DavFixture();
        using var http = new HttpClient(new FixtureHttp(server.SendAsync));
        var sender = new WebDavSync(source, http, a.Clock);
        var receiver = new WebDavSync(peer, http, b.Clock);
        await sender.SyncOnceAsync(); // Establish an empty snapshot, so subsequent edits arrive as operations.
        await receiver.SyncOnceAsync();
        string large = new string('a', 13000);
        await source.History.SaveAsync(new() { Content = large });
        await sender.SyncOnceAsync();
        await source.History.SaveAsync(new() { Content = "later operation" });
        await sender.SyncOnceAsync();

        server.HideBlobs = true;
        var failed = await receiver.SyncOnceAsync();
        Assert.Equal(0, failed.Applied);
        Assert.True(failed.Unreadable > 0);
        Assert.Empty((await peer.History.QueryAsync(new())).Entries);

        server.HideBlobs = false;
        Assert.Equal(2, (await receiver.SyncOnceAsync()).Applied);
        var clips = (await peer.History.QueryAsync(new(IncludePayload: true))).Entries;
        Assert.Contains(clips, item => item.Content == large);
        Assert.Contains(clips, item => item.Content == "later operation");
    }

    [Fact]
    public async Task WebDAV_replays_snapshots_when_the_receivers_content_filter_widens()
    {
        using var a = new TestProfile();
        using var b = new TestProfile();
        await using var source = await a.Open();
        await using var peer = await b.Open();
        await Configure(source, Key);
        await Configure(peer, Key);
        await peer.Settings.SaveAsync(new Dictionary<string, string>
        {
            ["cloud_sync_content_prefs"] = """{"text":false,"image":false,"file_path":true}"""
        });
        var server = new DavFixture();
        using var http = new HttpClient(new FixtureHttp(server.SendAsync));
        var sender = new WebDavSync(source, http, a.Clock);
        var receiver = new WebDavSync(peer, http, b.Clock);
        await source.History.SaveAsync(new() { Content = "share only after opting in" });
        const string file = @"D:\fixture\shared.txt";
        await source.History.SaveAsync(new() { ContentType = ClipboardContentType.File, IsExternal = true, Content = file });
        await sender.SyncOnceAsync();
        Assert.Equal(1, (await receiver.SyncOnceAsync()).Applied);
        var available = Assert.Single((await peer.History.QueryAsync(new(IncludePayload: true))).Entries);
        Assert.Equal(ClipboardContentType.File, available.ContentType);
        Assert.Equal(file, available.Content);

        await peer.Settings.SaveAsync(new Dictionary<string, string>
        {
            ["cloud_sync_content_prefs"] = """{"text":true,"image":false,"file_path":true}"""
        });
        Assert.Equal(1, (await receiver.SyncOnceAsync()).Applied);
        var clips = (await peer.History.QueryAsync(new(IncludePayload: true))).Entries;
        Assert.Equal(2, clips.Count);
        Assert.Contains(clips, item => item.Content == "share only after opting in");
        Assert.Equal(0, (await receiver.SyncOnceAsync()).Applied);
    }

    private static Task Configure(TierStorage storage, string key) => storage.Settings.SaveAsync(new Dictionary<string, string>
    {
        ["cloud_sync_enabled"] = "true", ["cloud_sync_webdav_url"] = "https://dav.invalid/folder",
        ["cloud_sync_webdav_base_path"] = "shared data", ["cloud_sync_webdav_username"] = "fixture",
        ["cloud_sync_webdav_password"] = "sample-password", ["e2e_key"] = key
    });

    private sealed class DavFixture
    {
        internal readonly Dictionary<string, byte[]> Files = new(StringComparer.Ordinal);
        private readonly HashSet<string> collections = new(StringComparer.Ordinal);
        internal bool RejectHead { get; set; }
        internal bool RejectMove { get; set; }
        internal bool HideBlobs { get; set; }

        internal async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("dav.invalid", request.RequestUri!.Host);
            Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
            string path = request.RequestUri.AbsolutePath.TrimEnd('/');
            Assert.StartsWith("/folder/shared%20data", path);
            switch (request.Method.Method)
            {
                case "MKCOL":
                    return Status(collections.Add(path) ? HttpStatusCode.Created : HttpStatusCode.MethodNotAllowed);
                case "PROPFIND":
                    Assert.Contains(path, collections);
                    XNamespace dav = "DAV:";
                    return new(HttpStatusCode.MultiStatus)
                    {
                        Content = new StringContent(new XElement(dav + "multistatus", Files.Keys
                            .Where(key => key.StartsWith(path + "/", StringComparison.Ordinal) && !key[(path.Length + 1)..].Contains('/'))
                            .Select(key => new XElement(dav + "response", new XElement(dav + "href", key)))).ToString())
                    };
                case "GET":
                    if (HideBlobs && path.Contains("/blobs/", StringComparison.Ordinal))
                        return Status(HttpStatusCode.NotFound);
                    return Files.TryGetValue(path, out byte[]? contents) ?
                        new(HttpStatusCode.OK) { Content = new ByteArrayContent(contents) } : Status(HttpStatusCode.NotFound);
                case "PUT":
                    if (RejectHead && path.EndsWith("/head.json", StringComparison.Ordinal))
                        return Status(HttpStatusCode.Forbidden);
                    Files[path] = await request.Content!.ReadAsByteArrayAsync(token);
                    return Status(HttpStatusCode.Created);
                case "MOVE":
                    if (RejectMove)
                        return Status(HttpStatusCode.MethodNotAllowed);
                    var dest = new Uri(Assert.Single(request.Headers.GetValues("Destination")));
                    Files[dest.AbsolutePath] = Files[path];
                    Files.Remove(path);
                    return Status(HttpStatusCode.Created);
                case "DELETE":
                    Files.Remove(path);
                    return Status(HttpStatusCode.NoContent);
                default:
                    throw new InvalidOperationException(request.Method.Method);
            }
        }

        private static HttpResponseMessage Status(HttpStatusCode code) => new(code);
    }
}
