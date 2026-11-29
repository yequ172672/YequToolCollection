using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

internal sealed record LanHttpRequest(string Method, string Path, string Query, Dictionary<string, string> Headers, int ContentLength)
{
    internal string? Header(string name) => Headers.GetValueOrDefault(name);

    internal static async Task<LanHttpRequest> ReadAsync(NetworkStream network, CancellationToken token)
    {
        // Read exactly the HTTP header so any immediately following WebSocket
        // frame is left for the platform WebSocket implementation.
        byte[] buffer = new byte[16 * 1024];
        int count = 0;
        while (count < buffer.Length)
        {
            if (await network.ReadAsync(buffer.AsMemory(count, 1), token).ConfigureAwait(false) == 0)
                throw new EndOfStreamException();
            count++;
            if (count >= 4 && buffer.AsSpan(count - 4, 4).SequenceEqual("\r\n\r\n"u8))
                break;
        }
        if (count == buffer.Length || buffer.AsSpan(0, count).Contains((byte)0))
            throw new InvalidDataException("Invalid LAN transfer HTTP header.");
        string[] lines = Encoding.Latin1.GetString(buffer, 0, count - 4).Split("\r\n", StringSplitOptions.None);
        string[] start = lines[0].Split(' ');
        if (start.Length != 3 || start[2] is not ("HTTP/1.1" or "HTTP/1.0") ||
            !start[1].StartsWith('/') || start[1].StartsWith("//", StringComparison.Ordinal) ||
            start[1].Any(ch => char.IsControl(ch) || ch is '\\' or '#'))
            throw new InvalidDataException("Invalid LAN transfer request.");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon < 1 || !line.AsSpan(0, colon).ToString().All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-') ||
                !headers.TryAdd(line[..colon], line[(colon + 1)..].Trim()))
                throw new InvalidDataException("Invalid LAN transfer HTTP header.");
        }
        if (headers.ContainsKey("Transfer-Encoding"))
            throw new InvalidDataException("Chunked HTTP request bodies are unsupported.");
        int length = 0;
        if (headers.TryGetValue("Content-Length", out var size) &&
            (!int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out length) ||
                length is < 0 or > LanTransferProtocol.MaxBody))
            throw new InvalidDataException("Invalid LAN request body length.");
        string[] target = start[1].Split('?', 2);
        return new(start[0], target[0], target.Length > 1 ? target[1] : "", headers, length);
    }
}

internal static class LanHttpResponse
{
    internal static async Task WriteAsync(NetworkStream stream, string status, byte[] body, CancellationToken token,
        string media = "application/octet-stream", string? cookie = null)
    {
        await HeaderAsync(stream, status, media, body.LongLength, token, cookie).ConfigureAwait(false);
        await stream.WriteAsync(body, token).ConfigureAwait(false);
    }

    internal static Task HeaderAsync(NetworkStream stream, string status, string media, long length, CancellationToken token,
        string? cookie = null)
    {
        string header = FormattableString.Invariant(
            $"HTTP/1.1 {status}\r\nContent-Type: {media}\r\nContent-Length: {length}\r\nConnection: close\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\n");
        if (media.StartsWith("text/html", StringComparison.Ordinal))
            header += "Content-Security-Policy: default-src 'none'; script-src 'self'; style-src 'self'; " +
                "connect-src 'self' ws:; form-action 'none'; base-uri 'none'; frame-ancestors 'none'\r\n";
        return stream.WriteAsync(Encoding.ASCII.GetBytes(header + (cookie is null ? "" : $"Set-Cookie: {cookie}\r\n") + "\r\n"),
            token).AsTask();
    }
}
