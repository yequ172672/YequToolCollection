using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class StorageCodecTests
{
    [Fact]
    public void Hash_vectors_and_storage_framing_match_Tier()
    {
        Assert.Equal(5379393474178521090UL, TierHash.Bytes("tiez"u8));
        Assert.Equal(0xd1fba762150c532cUL, TierHash.SipHash13([]));
        Assert.Equal(1335831723L, TierHash.Fnv1a("hello"u8));
        Assert.Equal(1L, TierHash.Fnv1a([0xcc, 0x24, 0x31, 0xc4]));
        Assert.Equal(TierHash.Text("a\n你好\nb"), TierHash.Text("a\r\n你好\rb"));
        Assert.Equal(TierHash.SipHash13([.. "你好"u8, 0xff]), TierHash.Text("你好"));
        Assert.NotEqual(TierHash.Text("hello"), TierHash.Text(" hello"));
        Assert.Equal(TierHash.Sync(ClipboardContentType.Text, "a\nb"), TierHash.Sync(ClipboardContentType.Text, "a\r\nb"));

        using var profile = new TestProfile();
        var path = Path.Combine(profile.DirectoryPath, "image.png");
        byte[] image = [0, 1, 2, 3, 250, 251, 252];
        File.WriteAllBytes(path, image);
        string data = "data:image/png;base64," + Convert.ToBase64String(image);
        Assert.Equal(TierHash.Fnv1a(image), TierHash.Sync(ClipboardContentType.Image, data));
        Assert.Equal(TierHash.Sync(ClipboardContentType.Image, data), TierHash.Sync(ClipboardContentType.Image, path));
        Assert.Equal(TierHash.Fnv1a("missing.png"u8), TierHash.Sync(ClipboardContentType.Image, "  missing.png  "));
    }

    [Fact]
    public void Windows_DPAPI_and_AES_GCM_interoperate_with_Tier_envelopes()
    {
        using var profile = new TestProfile();
        using var first = new TierSecretProtector(profile.DirectoryPath);
        Assert.False(first.TryUnprotect("enc1:unreadable", out _));
        Assert.False(File.Exists(profile.KeyPath));
        string encrypted = first.Protect(" 剪贴板 🔒\n ");
        string next = first.Protect(" 剪贴板 🔒\n ");
        Assert.StartsWith("enc1:", encrypted);
        Assert.NotEqual(encrypted, next);
        Assert.True(File.Exists(profile.KeyPath));

        byte[] key = WindowsDpapi.Unprotect(File.ReadAllBytes(profile.KeyPath));
        Assert.Equal(32, key.Length);
        byte[] packet = Convert.FromBase64String(encrypted[5..]);
        byte[] plaintext = new byte[packet.Length - 28];
        using (var aes = new AesGcm(key, 16))
            aes.Decrypt(packet.AsSpan(0, 12), packet.AsSpan(12, plaintext.Length), packet.AsSpan(packet.Length - 16), plaintext);
        Assert.Equal(" 剪贴板 🔒\n ", Encoding.UTF8.GetString(plaintext));
        using var second = new TierSecretProtector(profile.DirectoryPath);
        Assert.True(second.TryUnprotect(encrypted, out var read));
        Assert.Equal(" 剪贴板 🔒\n ", read);

        packet[^1] ^= 1;
        Assert.False(second.TryUnprotect("enc1:" + Convert.ToBase64String(packet), out _));
        string legacy = "dpapi:" + Convert.ToBase64String(WindowsDpapi.Protect("legacy clear"u8.ToArray()));
        Assert.True(second.TryUnprotect(legacy, out read));
        Assert.Equal("legacy clear", read);
        Assert.True(second.TryUnprotect(first.Protect(legacy), out read));
        Assert.Equal("legacy clear", read);
        Assert.True(second.TryUnprotect("plain:enc1:literal", out read));
        Assert.Equal("enc1:literal", read);
        Assert.True(second.TryUnprotect(first.Protect("plain:literal"), out read));
        Assert.Equal("plain:literal", read);

        using var portable = new TierSecretProtector(profile.DirectoryPath, portable: true);
        Assert.Equal("portable text", portable.Protect("portable text"));
        Assert.True(portable.TryUnprotect(encrypted, out read));
        Assert.Equal(" 剪贴板 🔒\n ", read);
        CryptographicOperations.ZeroMemory(key);
    }

    [Fact]
    public async Task Protects_all_six_setting_keys_and_preserves_unavailable_values_and_key()
    {
        using var profile = new TestProfile();
        string[] keys = ["mqtt_password", "mqtt_username", "ai_profiles", "cloud_sync_api_key", "cloud_sync_webdav_password", "e2e_key"];
        string actual = """[{"apiKey":"literal","futureField":true}]""";
        await using (var storage = await profile.Open(portable: false))
        {
            await storage.Settings.SaveAsync(keys.ToDictionary(key => key, _ => actual));
            var view = await storage.Settings.LoadAsync();
            foreach (string key in keys)
            {
                Assert.Equal(actual, view.Get(key));
                Assert.StartsWith("enc1:", profile.Scalar<string>("SELECT value FROM settings WHERE key=$key", ("$key", key)));
            }
            var secrets = profile.Scalar<long>("SELECT COUNT(DISTINCT value) FROM settings WHERE substr(value,1,5)='enc1:'");
            Assert.Equal(6, secrets);
        }
        string unreadable = profile.Scalar<string>("SELECT value FROM settings WHERE key='mqtt_password'");
        byte[] malformedKey = [7, 8, 9];
        File.WriteAllBytes(profile.KeyPath, malformedKey);
        await using (var storage = await profile.Open(portable: false))
        {
            var view = await storage.Settings.LoadAsync();
            Assert.Equal(6, view.UnavailableKeys.Count);
            Assert.Null(view.Get("mqtt_password"));
            await storage.Settings.SaveAsync(new Dictionary<string, string> { ["mqtt_password"] = "", ["unknown"] = "kept" });
            Assert.Equal("kept", (await storage.Settings.LoadAsync()).Get("unknown"));
            await Assert.ThrowsAsync<InvalidDataException>(() => storage.Settings.SaveAsync(
                new Dictionary<string, string> { ["mqtt_password"] = "replacement" }));
            await Assert.ThrowsAsync<CryptographicException>(() => storage.History.SaveAsync(new()
                { Content = "sensitive draft", Tags = ["PASSWORD"] }));
            Assert.Equal(unreadable, profile.Scalar<string>("SELECT value FROM settings WHERE key='mqtt_password'"));
            Assert.Equal(malformedKey, File.ReadAllBytes(profile.KeyPath));
        }

        File.Delete(profile.KeyPath);
        await using var missingKeyStorage = await profile.Open(portable: false);
        await Assert.ThrowsAsync<FileNotFoundException>(() => missingKeyStorage.History.SaveAsync(new()
            { Content = "another draft", Tags = ["sensitive"] }));
        Assert.False(File.Exists(profile.KeyPath));
    }

    [Fact]
    public async Task Legacy_secret_rewrites_are_preceded_by_a_readable_backup()
    {
        using var profile = new TestProfile();
        profile.CreateTierFixture(20);
        string legacy = "dpapi:" + Convert.ToBase64String(WindowsDpapi.Protect("original"u8.ToArray()));
        profile.Execute("INSERT INTO settings(key,value) VALUES('mqtt_password',$value)", ("$value", legacy));
        await using var storage = await profile.Open(portable: false);
        Assert.Equal("original", (await storage.Settings.LoadAsync()).Get("mqtt_password"));
        await storage.Settings.SaveAsync(new Dictionary<string, string> { ["mqtt_password"] = "changed" });
        Assert.Equal("changed", (await storage.Settings.LoadAsync()).Get("mqtt_password"));
        string backup = Path.Combine(profile.DirectoryPath, "clipboard.db.pre-encryption-v1.bak.clipboardplus");
        using var connection = TierStorage.OpenConnection(backup, Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly);
        using var tx = connection.BeginTransaction(deferred: true);
        Assert.Equal(legacy, tx.Scalar("SELECT value FROM settings WHERE key='mqtt_password'"));
    }

    [Fact]
    public async Task Settings_patch_retains_unrecognized_properties_and_unrelated_keys()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        await storage.Settings.SaveAsync(new Dictionary<string, string>
        {
            ["cloud_sync_content_prefs"] = """{"text":true,"image":true,"future":{"types":["url",17]}}""",
            ["plugin.future"] = "opaque"
        });
        using (var edit = JsonDocument.Parse("false"))
            await storage.Settings.PatchJsonObjectAsync("cloud_sync_content_prefs",
                new Dictionary<string, JsonElement> { ["image"] = edit.RootElement });
        var settings = await storage.Settings.LoadAsync();
        Assert.Equal("opaque", settings.Get("plugin.future"));
        using var saved = JsonDocument.Parse(settings.Get("cloud_sync_content_prefs")!);
        Assert.False(saved.RootElement.GetProperty("image").GetBoolean());
        Assert.True(saved.RootElement.GetProperty("text").GetBoolean());
        Assert.Equal(17, saved.RootElement.GetProperty("future").GetProperty("types")[1].GetInt32());
    }

    [Fact]
    public void Profiles_follow_Tier_precedence_and_test_override_is_isolated()
    {
        using var fixture = new TestProfile();
        string roaming = Mk("roaming");
        string local = Mk("local");
        string release = Mk("roaming", "com.tiez.app");
        string install = Mk("install");
        string redirect = Mk("redirected");
        string legacy = Mk("local", "贴汁");
        string oldRedirect = Mk("old-redirect");
        string portable = Mk("install", "data");
        File.WriteAllText(Path.Combine(release, "datapath.txt"), " \uFEFF" + redirect);
        File.WriteAllText(Path.Combine(legacy, "datapath.txt"), oldRedirect + "\n");
        File.WriteAllText(Path.Combine(oldRedirect, "clipboard.db"), "");
        string executable = Path.Combine(install, "tiez-app.exe");
        var locator = new TierProfileLocator(roaming, local);
        Assert.Equal(portable, locator.Discover(executable).Tier!.Directory);

        Directory.Delete(portable);
        File.WriteAllText(Path.Combine(release, "datapath.txt"), redirect + "\n", new UTF8Encoding(true));
        var redirected = locator.Discover(executable);
        Assert.Equal(redirect, redirected.Tier!.Directory);
        Assert.Equal(oldRedirect, Assert.Single(redirected.Legacy).Directory);
        Assert.Equal(Path.Combine(roaming, "ClipboardPlus", "clipboard.db"), redirected.ClipboardPlus.DatabasePath);
        Assert.Equal(redirected.ClipboardPlus, locator.ReadSelection(redirected));
        locator.SaveSelection(oldRedirect);
        Assert.Equal(redirected.ClipboardPlus, locator.ReadSelection(redirected));
        string invalid = Mk("Foo.APP");
        File.WriteAllText(Path.Combine(release, "datapath.txt"), invalid + Path.DirectorySeparatorChar);
        Assert.Equal(release, locator.Discover(executable).Tier!.Directory);

        var isolated = locator.Discover(executable, Mk("isolated"));
        Assert.Null(isolated.Tier);
        Assert.Empty(isolated.Legacy);
        Assert.Equal(Path.Combine(fixture.DirectoryPath, "isolated", "clipboard.db"), isolated.TestOverride!.DatabasePath);
        Assert.Equal(isolated.TestOverride, locator.ReadSelection(isolated));

        string Mk(params string[] parts) =>
            Directory.CreateDirectory(Path.Combine([fixture.DirectoryPath, .. parts])).FullName;
    }
}
