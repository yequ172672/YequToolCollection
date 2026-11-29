namespace YequToolCollection.Features.Clipboard.Infrastructure;

internal static class LanWebPage
{
    internal static readonly IReadOnlyDictionary<string, Asset> Assets = new Dictionary<string, Asset>(StringComparer.Ordinal)
    {
        ["/"] = Load("index.html", "text/html; charset=utf-8"),
        ["/lan.css"] = Load("lan.css", "text/css; charset=utf-8"),
        ["/lan.js"] = Load("lan.js", "text/javascript; charset=utf-8"),
        ["/lan-crypto.js"] = LoadCrypto(),
    };

    private static Asset LoadCrypto()
    {
        var script = Load("lan-crypto.js", "text/javascript; charset=utf-8");
        var license = Load("lan-crypto.LICENSE.txt", "text/plain; charset=utf-8");
        return script with { Content = [.. "/*\n"u8, .. license.Content, .. "\n*/\n"u8, .. script.Content] };
    }

    private static Asset Load(string file, string media)
    {
        using var data = typeof(LanWebPage).Assembly.GetManifestResourceStream("YequToolCollection.Features.Clipboard.Infrastructure.LanWeb." + file)
            ?? throw new InvalidOperationException($"The LAN web asset {file} is missing.");
        using var bytes = new MemoryStream();
        data.CopyTo(bytes);
        return new(bytes.ToArray(), media);
    }

    internal sealed record Asset(byte[] Content, string Media);
}
