using System.Net.Http;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

internal static class HttpPayload
{
    internal static async Task<byte[]> ReadAsync(HttpContent content, int limit, CancellationToken token)
    {
        if (content.Headers.ContentLength > limit)
            throw new InvalidDataException("The response exceeds the size limit.");
        await using var source = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var result = new MemoryStream();
        byte[] buffer = new byte[Math.Min(64 * 1024, limit + 1)];
        int read;
        while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (result.Length + read > limit)
                throw new InvalidDataException("The response exceeds the size limit.");
            result.Write(buffer, 0, read);
        }
        return result.ToArray();
    }
}
