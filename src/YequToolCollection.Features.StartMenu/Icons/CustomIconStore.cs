using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace YequToolCollection.Features.StartMenu.Icons;

public sealed class CustomIconStore(string directoryPath, Func<byte[], string, Task> validateImage)
{
    public const int MaximumSvgLength = 512 * 1024;
    private const int MaximumNetworkIconBytes = 5 * 1024 * 1024;
    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(15) };

    private readonly string IconDirectory = Path.Combine(directoryPath, "icons");

    public async Task<string> DownloadAsync(string sourceUrl, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw StartMenuErrors.WithMessage(new InvalidOperationException("Enter a valid HTTP or HTTPS image URL."),
                "EnterAValidHTTPOrHTTPSImageURL");
        }

        using var response =
            await HttpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaximumNetworkIconBytes)
        {
            throw StartMenuErrors.WithMessage(new InvalidOperationException("The image must be 5 MB or smaller."),
                "TheImageMustBe5MBOrSmaller");
        }

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (output.Length + read > MaximumNetworkIconBytes)
            {
                throw StartMenuErrors.WithMessage(new InvalidOperationException("The image must be 5 MB or smaller."),
                "TheImageMustBe5MBOrSmaller");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        Directory.CreateDirectory(IconDirectory);
        var extension = ResolveExtension(response.Content.Headers.ContentType?.MediaType, uri.AbsolutePath);
        var data = output.ToArray();
        if (extension == ".svg") ValidateSvg(Encoding.UTF8.GetString(data));
        await validateImage(data, extension);
        var path = Path.Combine(IconDirectory, $"network-{Convert.ToHexString(SHA256.HashData(data))}{extension}");
        await WriteAssetAsync(path, data, cancellationToken);
        return path;
    }

    public async Task<string> SaveSvgAsync(string source)
    {
        ValidateSvg(source);
        Directory.CreateDirectory(IconDirectory);
        var path = Path.Combine(IconDirectory, $"svg-{Hash(source)}.svg");
        var data = Encoding.UTF8.GetBytes(source);
        await validateImage(data, ".svg");
        await WriteAssetAsync(path, data, default);
        return path;
    }

    private static async Task WriteAssetAsync(string path, byte[] bytes, CancellationToken token)
    {
        string temporary = path + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, token);
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    internal static void ValidateSvg(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            throw StartMenuErrors.WithMessage(new InvalidOperationException("Enter SVG code."),
                "EnterSVGCode");
        }

        if (source.Length > MaximumSvgLength)
        {
            throw StartMenuErrors.WithMessage(new InvalidOperationException("SVG code must be 512 KB or smaller."),
                "SVGCodeMustBe512KBOrSmaller");
        }

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumSvgLength,
        };
        using var textReader = new StringReader(source);
        using var xmlReader = XmlReader.Create(textReader, settings);
        var document = new XmlDocument { XmlResolver = null };
        document.Load(xmlReader);
        if (document.DocumentElement is not { } root
            || !root.LocalName.Equals("svg", StringComparison.OrdinalIgnoreCase))
        {
            throw StartMenuErrors.WithMessage(new InvalidOperationException("The root element must be SVG."),
                "TheRootElementMustBeSVG");
        }

        foreach (XmlElement element in document.GetElementsByTagName("*"))
        {
            if (element.LocalName.Equals("script", StringComparison.OrdinalIgnoreCase)
                || element.LocalName.Equals("foreignObject", StringComparison.OrdinalIgnoreCase))
            {
                throw StartMenuErrors.WithMessage(new InvalidOperationException("SVG cannot contain scripts or embedded web content."),
                "SVGCannotContainScriptsOrEmbeddedWebContent");
            }

            foreach (XmlAttribute attribute in element.Attributes)
            {
                if (attribute.LocalName is not ("href" or "src"))
                {
                    continue;
                }

                var value = attribute.Value.Trim();
                if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    || value.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                    || value.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
                {
                    throw StartMenuErrors.WithMessage(new InvalidOperationException("SVG cannot reference external resources."),
                "SVGCannotReferenceExternalResources");
                }
            }
        }
    }

    private static string ResolveExtension(string? mediaType, string path)
    {
        var mediaExtension = mediaType?.ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/bmp" => ".bmp",
            "image/gif" => ".gif",
            "image/x-icon" or "image/vnd.microsoft.icon" => ".ico",
            "image/svg+xml" => ".svg",
            _ => string.Empty,
        };
        if (!string.IsNullOrEmpty(mediaExtension))
        {
            return mediaExtension;
        }

        var pathExtension = Path.GetExtension(path).ToLowerInvariant();
        return pathExtension is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".ico" or ".svg"
            ? pathExtension
            : ".png";
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..24];
}
