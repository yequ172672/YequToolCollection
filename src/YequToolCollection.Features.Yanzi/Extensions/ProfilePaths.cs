namespace YequToolCollection.Features.Yanzi.Extensions;

internal static class ProfilePaths
{
    internal static string YanziRoot(string profile) => Path.Combine(Path.GetFullPath(profile), "yanzi");

    internal static void ValidateRelativePath(string value)
    {
        if (value.Split('/', '\\').Any(segment => !LocalExtensionManifest.IsSafeSegment(segment)))
            throw new InvalidDataException($"Invalid extension entry path '{value}'.");
    }

    internal static string ResolveEntry(string root, string relativePath)
    {
        ValidateRelativePath(relativePath);
        var path = Path.Combine(root, Path.Combine(relativePath.Split('/', '\\')));
        RejectLinks(path);
        if (!File.Exists(path))
            throw new InvalidDataException($"The extension entry '{relativePath}' is missing.");
        return path;
    }

    internal static bool RejectLinks(string path)
    {
        var ancestors = new Stack<string>();
        for (var part = Path.GetFullPath(path); part is not null; part = Path.GetDirectoryName(part))
            ancestors.Push(part);

        while (ancestors.TryPop(out var part))
        {
            try
            {
                if ((File.GetAttributes(part) & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    throw new InvalidDataException($"A linked or device path is forbidden: '{part}'.");
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        return true;
    }

    internal static async Task WriteAtomicAsync(string destination, string data, CancellationToken token)
    {
        RejectLinks(destination);
        var folder = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(folder);
        var staging = Path.Combine(folder, $".write-{Guid.NewGuid():N}");
        try
        {
            await using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var writer = new StreamWriter(stream))
            {
                await writer.WriteAsync(data.AsMemory(), token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            RejectLinks(destination);
            File.Move(staging, destination, overwrite: true);
        }
        finally
        {
            File.Delete(staging);
        }
    }
}
