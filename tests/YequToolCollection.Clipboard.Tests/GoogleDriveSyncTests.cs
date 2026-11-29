using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Web;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Xunit;
using static YequToolCollection.Clipboard.Tests.GoogleOAuthClientTests;

namespace YequToolCollection.Clipboard.Tests;

public sealed class GoogleDriveSyncTests
{
    [Fact]
    public async Task Drive_round_trip_downloads_encrypted_snapshots_and_ops_and_preserves_WebDAV_index()
    {
        using var a = new TestProfile();
        using var b = new TestProfile();
        using var wrong = new TestProfile();
        await using var source = await a.Open();
        await using var peer = await b.Open();
        await using var wrongKey = await wrong.Open();
        var cloud = new DriveFixture();
        using var http = new HttpClient(new FixtureHttp(cloud.SendAsync));
        var sender = await ConfigureAsync(source, a, http, WebDavSyncTests.Key, expired: true);
        var receiver = await ConfigureAsync(peer, b, http, WebDavSyncTests.Key);
        var invalid = await ConfigureAsync(wrongKey, wrong, http, TierE2eKeys.GenerateKey());
        a.Execute("INSERT INTO cloud_sync_local_index(sync_key,digest) VALUES('webdav-only','preserve')");
        const string message = "round trip from device A";
        long id = await source.History.SaveAsync(new() { Content = message, Tags = ["work"] });
        await source.History.SaveAsync(new() { Content = "sensitive-data", Tags = ["sensitive"] });
        const string image = "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7";
        await source.History.SaveAsync(new() { ContentType = ClipboardContentType.Image, Content = "data:image/gif;base64," + image });

        Assert.Equal(GoogleDriveSyncState.Idle, sender.Status.State);
        cloud.DuringList = () => Assert.Equal(GoogleDriveSyncState.Syncing, sender.Status.State);
        Assert.Equal(2, (await sender.SyncOnceAsync()).Uploaded);
        cloud.DuringList = null;
        Assert.Equal(1, cloud.Refreshes);
        Assert.Equal(GoogleDriveSyncState.Succeeded, sender.Status.State);
        Assert.Equal("drive@example.test", sender.SignedInEmail("desktop-id"));
        var snapshot = Assert.Single(cloud.Files.Values);
        Assert.Contains("-snapshot-", snapshot.Name);
        using var keys = TierE2eKeys.Parse(WebDavSyncTests.Key)!;
        Assert.True(TierE2eKeys.IsSealed(snapshot.Bytes));
        Assert.Null(keys.Open(TierE2eKind.Ops, snapshot.Bytes));
        var plain = Encoding.UTF8.GetString(keys.Open(TierE2eKind.Snapshot, snapshot.Bytes)!);
        Assert.Contains(message, plain);
        Assert.DoesNotContain("sensitive-data", plain);
        Assert.Equal(0, (await sender.SyncOnceAsync()).Uploaded);
        Assert.Equal(0, cloud.Downloads);

        Assert.Equal(2, (await receiver.SyncOnceAsync()).Applied);
        var received = (await peer.History.QueryAsync(new(IncludePayload: true))).Entries;
        Assert.Equal(message, Assert.Single(received, item => item.ContentType == ClipboardContentType.Text).Content);
        Assert.Equal(Convert.FromBase64String(image), await File.ReadAllBytesAsync(
            Assert.Single(received, item => item.ContentType == ClipboardContentType.Image).Content));
        Assert.Equal(2, received.Count);
        var error = await Assert.ThrowsAsync<GoogleDriveKeyException>(() => invalid.SyncOnceAsync());
        Assert.Same(error, invalid.Status.Error);
        Assert.Equal(GoogleDriveSyncState.Failed, invalid.Status.State);
        Assert.Empty((await wrongKey.History.QueryAsync(new())).Entries);
        Assert.Single(cloud.Files);

        a.Clock.UnixTimeMilliseconds += 1_000;
        await source.History.DeleteAsync(id);
        Assert.Equal(1, (await sender.SyncOnceAsync()).Uploaded);
        var op = Assert.Single(cloud.Files.Values, file => file.Name.Contains("-ops-", StringComparison.Ordinal));
        Assert.True(TierE2eKeys.IsSealed(op.Bytes));
        Assert.NotNull(keys.Open(TierE2eKind.Ops, op.Bytes));
        Assert.Equal(1, (await receiver.SyncOnceAsync()).Applied);
        Assert.Empty((await peer.History.QueryAsync(new(ContentType: ClipboardContentType.Text))).Entries);
        Assert.True(cloud.PagedRequests > 0);
        Assert.Equal("preserve", a.Scalar<string>("SELECT digest FROM cloud_sync_local_index WHERE sync_key='webdav-only'"));
    }

    [Fact]
    public async Task Drive_requires_key_and_retries_after_HTTP_failure_with_resumable_large_upload()
    {
        using var fixture = new TestProfile();
        await using var storage = await fixture.Open();
        var cloud = new DriveFixture();
        using var http = new HttpClient(new FixtureHttp(cloud.SendAsync));
        var sync = await ConfigureAsync(storage, fixture, http, "");
        await Assert.ThrowsAsync<GoogleDriveKeyException>(() => sync.SyncOnceAsync());
        Assert.Equal(0, cloud.Lists);
        await storage.Settings.SaveAsync(new Dictionary<string, string> { [TierE2eKeys.SettingKey] = WebDavSyncTests.Key });
        await storage.History.SaveAsync(new() { Content = new string('Z', 5_001_000) });
        cloud.RejectAccessOnce = true;
        cloud.FailUpload = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => sync.SyncOnceAsync());
        Assert.Equal(1, cloud.Refreshes);
        Assert.Equal(GoogleDriveSyncState.Failed, sync.Status.State);
        Assert.Empty(cloud.Files);
        cloud.FailUpload = false;
        Assert.Equal(1, (await sync.SyncOnceAsync()).Uploaded);
        Assert.True(cloud.ResumableUsed);
        Assert.True(TierE2eKeys.IsSealed(Assert.Single(cloud.Files.Values).Bytes));
        Assert.Equal(0, (await sync.SyncOnceAsync()).Uploaded);
    }

    private static async Task<GoogleDriveSync> ConfigureAsync(TierStorage storage, TestProfile fixture, HttpClient http,
        string key, bool expired = false)
    {
        var session = new GoogleOAuthClient.Session("desktop-id", "test-sub", new("drive@example.test", null),
            "old-access", "drive-refresh", fixture.Clock.UnixTimeMilliseconds + (expired ? 0 : 3_600_000));
        await storage.Settings.SaveAsync(new Dictionary<string, string>
        {
            [GoogleOAuthClient.ClientIdKey] = session.ClientId, [GoogleOAuthClient.SessionKey] = JsonSerializer.Serialize(session),
            [TierE2eKeys.SettingKey] = key, [GoogleDriveSync.EnabledKey] = "true"
        });
        var oauth = new GoogleOAuthClient(storage.Settings, http, _ => throw new InvalidOperationException(), fixture.Clock);
        await oauth.RestoreAsync();
        return new(storage, oauth, http);
    }

    private sealed class DriveFixture
    {
        internal Dictionary<string, (string Name, byte[] Bytes)> Files { get; } = new();
        internal bool FailUpload, RejectAccessOnce, ResumableUsed;
        internal int Refreshes, Downloads, Lists, PagedRequests;
        internal Action? DuringList;
        private string? uploadName;

        internal async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "oauth2.googleapis.com")
            {
                var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(token));
                Assert.Equal("refresh_token", form["grant_type"]);
                Assert.Equal("drive-refresh", form["refresh_token"]);
                Assert.Null(form["client_secret"]);
                Refreshes++;
                return Grant("refreshed-access", null);
            }
            Assert.Equal("www.googleapis.com", uri.Host);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            if (RejectAccessOnce)
            {
                RejectAccessOnce = false;
                return new(HttpStatusCode.Unauthorized);
            }
            var query = HttpUtility.ParseQueryString(uri.Query);
            if (uri.AbsolutePath == "/upload/drive/v3/files")
            {
                if (FailUpload)
                    return new(HttpStatusCode.ServiceUnavailable);
                if (request.Method == HttpMethod.Put)
                {
                    Assert.Equal("fixture", query["upload_id"]);
                    return Store(uploadName!, await request.Content!.ReadAsByteArrayAsync(token));
                }
                if (query["uploadType"] == "resumable")
                {
                    ResumableUsed = true;
                    Assert.Equal("application/octet-stream", Assert.Single(request.Headers.GetValues("X-Upload-Content-Type")));
                    uploadName = await MetadataAsync(request.Content!, token);
                    var response = new HttpResponseMessage(HttpStatusCode.OK);
                    response.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=fixture");
                    return response;
                }
                Assert.Equal("multipart", query["uploadType"]);
                var parts = Assert.IsType<MultipartContent>(request.Content).ToArray();
                Assert.Equal("multipart/related", request.Content.Headers.ContentType?.MediaType);
                return Store(await MetadataAsync(parts[0], token), await parts[1].ReadAsByteArrayAsync(token));
            }
            if (uri.AbsolutePath == "/drive/v3/files")
            {
                Lists++;
                DuringList?.Invoke();
                Assert.Equal("appDataFolder", query["spaces"]);
                Assert.Contains("appProperties", query["q"]!);
                int offset = int.TryParse(query["pageToken"], out int index) ? index : 0;
                if (offset != 0)
                    PagedRequests++;
                return Json(new
                {
                    files = Files.Skip(offset).Take(1).Select(file => new { id = file.Key, name = file.Value.Name }),
                    nextPageToken = offset + 1 < Files.Count ? (offset + 1).ToString() : null
                });
            }
            Assert.StartsWith("/drive/v3/files/", uri.AbsolutePath);
            Assert.Equal("media", query["alt"]);
            Downloads++;
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Files[uri.Segments[^1]].Bytes) };
        }

        private HttpResponseMessage Store(string name, byte[] bytes)
        {
            Assert.True(TierE2eKeys.IsSealed(bytes));
            string id = "id-" + Files.Count;
            Files.Add(id, (name, bytes));
            return Json(new { id });
        }

        private static async Task<string> MetadataAsync(HttpContent content, CancellationToken token)
        {
            using var doc = JsonDocument.Parse(await content.ReadAsStringAsync(token));
            var root = doc.RootElement;
            Assert.Equal("appDataFolder", Assert.Single(root.GetProperty("parents").EnumerateArray()).GetString());
            Assert.Equal("v1", root.GetProperty("appProperties").GetProperty("clipboardplusSync").GetString());
            return root.GetProperty("name").GetString()!;
        }
    }
}
