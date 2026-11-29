using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class LanWebTests
{
    [Fact]
    public async Task Poll_pages_fit_the_client_limit_and_resume_without_skipping_messages()
    {
        using var fixture = new TestProfile();
        await using var server = new LanTransferServer(IPAddress.Loopback, 0, fixture.DirectoryPath);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
        using var client = new LanTransferClient(server.Pairing, http);
        string text = new('界', 200_000);
        var sent = Enumerable.Range(1, 5).Select(_ => server.SendText(text)).ToArray();
        Assert.Throws<InvalidDataException>(() => server.SendText(new string('\0', 750_000)));
        var tail = server.SendText("tail");
        Assert.Equal(sent[^1].Id + 1, tail.Id);

        var first = await client.PollAsync();
        Assert.InRange(first.Count, 1, sent.Length - 1);
        var second = await client.PollAsync(first[^1].Id);
        Assert.Equal(sent.Append(tail), first.Concat(second));
    }

    [Fact]
    public async Task Browser_landing_page_bootstraps_authenticated_chat_and_bundled_assets_on_a_fallback_port()
    {
        using var fixture = new TestProfile();
        using var busy = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        busy.Start();
        int preferred = ((IPEndPoint)busy.LocalEndpoint).Port;
        await using var server = new LanTransferServer(IPAddress.Loopback, preferred, fixture.DirectoryPath);
        Assert.NotEqual(preferred, server.Pairing.Endpoint.Port);
        using var handler = new SocketsHttpHandler { UseProxy = false };
        using var http = new HttpClient(handler) { BaseAddress = server.Pairing.Endpoint, Timeout = TimeSpan.FromSeconds(10) };
        using var unpaired = await http.GetAsync("/");
        Assert.Equal(HttpStatusCode.Unauthorized, unpaired.StatusCode);

        using var page = await http.GetAsync(server.Pairing.QrPayload);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        Assert.Contains("HttpOnly; SameSite=Strict", Assert.Single(page.Headers.GetValues("Set-Cookie")));
        Assert.Contains("frame-ancestors 'none'", Assert.Single(page.Headers.GetValues("Content-Security-Policy")));
        string html = await page.Content.ReadAsStringAsync();
        Assert.Contains("<form id=\"chat\">", html);
        Assert.Contains("<form id=\"transfer\">", html);
        Assert.Contains("src=\"/lan.js\"", html);
        Assert.DoesNotContain(server.Pairing.Key, html);
        Assert.DoesNotContain(server.Pairing.Token, html);
        Assert.Contains("/s/upload-chunk", await http.GetStringAsync("/lan.js"));
        Assert.Contains("TiezLanCrypto", await http.GetStringAsync("/lan-crypto.js"));
        Assert.Contains("color-scheme", await http.GetStringAsync("/lan.css"));

        byte[] key = LanTransferProtocol.DecodeKey(server.Pairing.Key);
        var chat = new LanTransferProtocol.Chat("Hello from the browser", "web-fixture", "Browser");
        using var body = new ByteArrayContent(LanTransferProtocol.Seal(key, "text", JsonSerializer.SerializeToUtf8Bytes(chat, LanTransferProtocol.Json)));
        using var sent = await http.PostAsync("/s/send-text", body);
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        var reply = server.SendText("Hello back");
        byte[] sealedPoll = await http.GetByteArrayAsync("/s/poll");
        byte[] polled = LanTransferProtocol.Open(key, "poll", sealedPoll);
        var messages = JsonSerializer.Deserialize<LanMessage[]>(polled, LanTransferProtocol.Json)!;
        Assert.Collection(messages, incoming => Assert.Equal(chat.Content, incoming.Content), outgoing => Assert.Equal(reply, outgoing));
    }

    [Fact]
    public void Pairing_qr_renders_a_square_matrix_svg_and_png_with_the_same_dimensions()
    {
        var pairing = new LanPairing(new Uri("http://[fd00::42]:28462"), new string('a', 64), WebDavSyncTests.Key);
        Assert.Equal(pairing, LanPairing.Parse(pairing.QrPayload));
        var qr = pairing.CreateQrCode(pixelsPerModule: 4);
        int size = qr.Matrix.Count;
        Assert.InRange(size, 29, 185);
        Assert.All(qr.Matrix, row => Assert.Equal(size, row.Count));
        Assert.All(qr.Matrix.Take(4), row => Assert.DoesNotContain(true, row));
        Assert.True(qr.Matrix[4][4]);
        Assert.True(qr.Matrix[4][size - 5]);
        Assert.True(qr.Matrix[size - 5][4]);
        Assert.Contains("<svg", qr.Svg);
        Assert.DoesNotContain(pairing.Key, qr.Svg);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, qr.Png[..8]);
        Assert.Equal(size * 4, BinaryPrimitives.ReadInt32BigEndian(qr.Png.AsSpan(16, 4)));
        Assert.Equal(size * 4, BinaryPrimitives.ReadInt32BigEndian(qr.Png.AsSpan(20, 4)));
    }
}
