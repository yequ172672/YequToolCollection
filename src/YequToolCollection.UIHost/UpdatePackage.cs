using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using YequToolCollection.Maintenance;

namespace YequToolCollection.UIHost;

internal sealed class UpdatePackage(HttpClient client)
{
    private const long MaxDownload = 1024L * 1024 * 1024;
    private const long MaxExtracted = 4 * MaxDownload;
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(value =>
    {
        uint crc = (uint)value;
        for (int bit = 0; bit < 8; bit++)
            crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        return crc;
    }).ToArray();

    internal async Task<string> PrepareAsync(GitHubRelease release, string stage, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(30));
        var token = deadline.Token;
        var zip = Path.Combine(stage, GitHubUpdateChecker.PackageName);
        var asset = release.Package ?? throw new InvalidDataException("The release has no Windows x64 package.");
        string? expected = asset.Digest is { Length: > 0 } digest && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            ? ParseChecksum(digest[7..]) : null;
        if (release.Checksum is { } checksum)
        {
            using var content = new MemoryStream();
            await DownloadAsync(checksum, release.Tag, GitHubUpdateChecker.PackageName + ".sha256", content, 8192, token)
                .ConfigureAwait(false);
            string sidecar = ParseChecksum(System.Text.Encoding.UTF8.GetString(content.ToArray()).TrimStart('\uFEFF'));
            if (expected is not null && !expected.Equals(sidecar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Release checksums disagree.");
            expected = sidecar;
        }
        await using (var output = new FileStream(zip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, true))
        {
            await DownloadAsync(asset, release.Tag, GitHubUpdateChecker.PackageName, output, MaxDownload, token)
                .ConfigureAwait(false);
            if (expected is not null)
            {
                output.Position = 0;
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(output, token).ConfigureAwait(false));
                if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Release package SHA-256 does not match.");
            }
        }
        string payload = Path.Combine(stage, "payload");
        await Task.Run(() => Extract(zip, payload, token), token).ConfigureAwait(false);
        PayloadLayout.Validate(payload);
        var host = FileVersionInfo.GetVersionInfo(Path.Combine(payload, "UI", "YequToolCollection.UIHost.dll"));
        var runner = FileVersionInfo.GetVersionInfo(Path.Combine(payload, PayloadLayout.Executable));
        if (!GitHubUpdateChecker.SameVersion(release.Tag, host.ProductVersion ?? "") ||
            !GitHubUpdateChecker.SameVersion(release.Tag, runner.ProductVersion ?? ""))
            throw new InvalidDataException("The payload version does not match the release tag.");
        File.Delete(zip);
        return payload;
    }

    private async Task DownloadAsync(GitHubReleaseAsset asset, string tag, string filename, Stream target, long maximum,
        CancellationToken token)
    {
        var url = GitHubUpdateChecker.DownloadUrl(tag, filename);
        if (asset.Url != url || asset.Size <= 0 || asset.Size > maximum)
            throw new InvalidDataException("Unexpected release asset.");
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri is { } finalUri && finalUri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("A release asset redirected outside HTTPS.");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[81920];
        long count = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            count += read;
            if (count > asset.Size) throw new InvalidDataException("Unexpected release asset size.");
            await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
        if (count != asset.Size) throw new InvalidDataException("Incomplete release asset.");
    }

    internal static string ParseChecksum(string text)
    {
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 2 || parts[0].Length != 64 || !parts[0].All(Uri.IsHexDigit) ||
            (parts.Length == 2 && parts[1].TrimStart('*') != GitHubUpdateChecker.PackageName))
            throw new InvalidDataException("Invalid release SHA-256 checksum.");
        return parts[0];
    }

    internal static void Extract(string zip, string payload, CancellationToken token)
    {
        Directory.CreateDirectory(payload);
        using var archive = ZipFile.OpenRead(zip);
        var buffer = new byte[81920];
        long total = 0;
        if (archive.Entries.Count > 20_000) throw new InvalidDataException("Too many package entries.");
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            var path = entry.FullName.Replace('\\', '/');
            bool directory = path.EndsWith('/');
            var segments = path.TrimEnd('/').Split('/');
            if (segments.Any(segment => segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ') ||
                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                IsDeviceName(segment.Split('.')[0])) ||
                ((uint)entry.ExternalAttributes & 0xf0000000u) == 0xa0000000u ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Unsafe path or file type in release ZIP.");
            var destination = Path.Combine(payload, Path.Combine(segments));
            if (directory)
            {
                if (entry.Length != 0) throw new InvalidDataException("Unexpected data in ZIP directory.");
                Directory.CreateDirectory(destination);
                continue;
            }
            if (entry.Length > MaxExtracted - total) throw new InvalidDataException("Release ZIP is too large.");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var input = entry.Open();
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            long length = 0;
            uint crc = uint.MaxValue;
            int count;
            while ((count = input.Read(buffer)) != 0)
            {
                token.ThrowIfCancellationRequested();
                length += count;
                if (length > entry.Length) throw new InvalidDataException("Unexpected ZIP entry size.");
                for (int index = 0; index < count; index++)
                    crc = (crc >> 8) ^ CrcTable[(byte)(crc ^ buffer[index])];
                output.Write(buffer, 0, count);
            }
            if (length != entry.Length || ~crc != entry.Crc32)
                throw new InvalidDataException("ZIP entry integrity check failed.");
            total += length;
        }
    }

    private static bool IsDeviceName(string name) => name.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL" ||
        (name.Length == 4 && name[3] is >= '0' and <= '9' or '¹' or '²' or '³' &&
         (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)));
}
