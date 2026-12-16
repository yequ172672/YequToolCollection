using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using YequToolCollection.Features.Clipboard.Core;
using static YequToolCollection.Features.Clipboard.Infrastructure.ClipboardOwnerWindow;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed class Win32ClipboardPort : ITransientClipboardPort, IAsyncDisposable
{
    private const uint Bitmap = 2, Dib = 8, UnicodeText = 13, DropFiles = 15, DibV5 = 17;
    private const string SelfMarker = "ClipboardPlus.SelfWrite.v1";
    private const string HtmlFormat = "HTML Format";
    private const string RtfFormat = "Rich Text Format";
    private const string Exclude = "ExcludeClipboardContentFromMonitorProcessing";
    private const string History = "CanIncludeInClipboardHistory";
    private const string Cloud = "CanUploadToCloudClipboard";
    private const string OleDataObject = "DataObject";
    private const uint FirstRegistered = 0xc000;
    private static ReadOnlySpan<byte> SelfMarkerPrefix => "ClipboardPlus.SelfWrite.v1"u8;
    private const int MaxTextBytes = 16 * 1024 * 1024;
    private const int MaxNamedBytes = 1_500_000;
    private const int MaxNamedTotal = 4_000_000;
    private const int MaxTransientBytes = 128 * 1024 * 1024;
    private static readonly string[] PrivateNames = [Exclude, "Clipboard Viewer Ignore", "Concealed Clipboard Type"];
    private static readonly string[] UnsafeNamedParts =
    [
        "tiff", "emf", "wmf", "metafile", "object descriptor", "link source", "embed source", "embedded object",
        "ole private data", "shell idlist array", "preferred dropeffect", "performed dropeffect",
        "filegroupdescriptor", "filecontents", "uniformresourcelocator", "shell object offsets",
        "chromium internal", "snowshotscreenshot"
    ];
    private static readonly string[] InternalNames =
    [
        OleDataObject, "DataObjectAttributes", "DataObjectAttributesRequiringElevation", "AsyncFlag",
        "FileName", "FileNameW", "ZoneIdentifier", "Paste Succeeded", "Logical Performed DropEffect",
        "DIB", "DIBV5", "DeviceIndependentBitmap"
    ];
    // The same safe HGLOBAL standard formats used by Tier for spreadsheet companions.
    private static readonly HashSet<uint> StandardRichFormats = [4, 5, 6, 10, 11, 12];
    private readonly Dictionary<string, uint> formatIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly TaskCompletionSource<ClipboardOwnerWindow> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly byte[] signature = [.. SelfMarkerPrefix, .. Guid.NewGuid().ToByteArray()];
    private uint? selfSequence;
    private int disposing;

    public Win32ClipboardPort()
    {
        var thread = new Thread(Run) { IsBackground = true, Name = "ClipboardPlus clipboard STA" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private void Run()
    {
        try
        {
            using (var window = new ClipboardOwnerWindow())
            {
                ready.SetResult(window);
                window.Run();
            }
            stopped.SetResult();
        }
        catch (Exception error)
        {
            ready.TrySetException(error);
            stopped.TrySetException(error);
        }
    }

    public Task<ClipboardSnapshot?> ReadAsync(uint sequence, CancellationToken cancellationToken = default) =>
        ReadAsync(new ClipboardChange(sequence), cancellationToken);

    public Task<ClipboardSnapshot?> ReadAsync(ClipboardChange change, CancellationToken cancellationToken = default) =>
        InvokeAsync((window, token) => ReadOnStaAsync(window.Handle, change, token), cancellationToken);

    public Task<uint> WriteAsync(ClipboardSnapshot payload, CancellationToken cancellationToken = default) =>
        WriteSnapshotAsync(payload, true, cancellationToken);

    internal Task<uint> WriteUserCopyAsync(ClipboardSnapshot payload, CancellationToken cancellationToken) =>
        WriteSnapshotAsync(payload, false, cancellationToken);

    private Task<uint> WriteSnapshotAsync(ClipboardSnapshot payload, bool markSelf, CancellationToken cancellationToken) =>
        InvokeAsync(async (window, token) =>
        {
            var formats = BuildFormats(payload);
            return await PublishAsync(window.Handle, formats, null, token, markSelf) ??
                throw new IOException("The clipboard could not be opened for publication.");
        }, cancellationToken);

    internal Task<uint> WritePrivateTextAsync(string text, CancellationToken cancellationToken) =>
        InvokeAsync(async (window, token) =>
        {
            var formats = BuildFormats(new(0, text));
            foreach (string name in new[] { Exclude, History, Cloud })
                formats.Add(new(FormatId(name), new byte[4]));
            return await PublishAsync(window.Handle, formats, null, token) ??
                throw new IOException("The clipboard could not be opened for private publication.");
        }, cancellationToken);

    public Task<ITransientClipboardWrite> WriteTransientAsync(ClipboardSnapshot payload, CancellationToken cancellationToken = default) =>
        InvokeAsync<ITransientClipboardWrite>(async (window, token) =>
        {
            var formats = BuildFormats(payload);
            if (!await OpenAsync(window.Handle, null, token))
                throw new IOException("The clipboard could not be opened for transient paste.");
            List<NativeFormat> original;
            uint originalSequence;
            try
            {
                originalSequence = GetClipboardSequenceNumber();
                original = ReadForRestore();
                if (originalSequence != GetClipboardSequenceNumber())
                    throw new IOException("The clipboard changed while preparing a transient paste.");
            }
            finally { Native.CloseClipboard(); }

            uint sequence = await PublishAsync(window.Handle, formats, originalSequence, token) ??
                throw new IOException("The clipboard changed before transient paste could publish.");
            return new TransientWrite(this, sequence, original);
        }, cancellationToken);

    private async Task<T> InvokeAsync<T>(Func<ClipboardOwnerWindow, CancellationToken, Task<T>> work, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposing) != 0, this);
        var window = await ready.Task.WaitAsync(token).ConfigureAwait(false);
        return await window.InvokeAsync(() => work(window, token), token).ConfigureAwait(false);
    }

    private async Task<ClipboardSnapshot?> ReadOnStaAsync(nint window, ClipboardChange change, CancellationToken token)
    {
        if (change.IsSelfWrite || change.Sequence == selfSequence || change.Sequence != GetClipboardSequenceNumber())
            return null;
        var source = change.SourceApp.Length == 0
            ? Win32Windows.SourceIdentity(GetClipboardOwner()) : (change.SourceApp, change.SourceAppPath, change.SourceProcessId);
        var office = IsOfficeSource(source.Item1);
        bool spreadsheet = IsSpreadsheetSource(source.Item1);
        bool screenshot = ContentPolicy.IsSnowShotSource(source.Item1);
        if (office)
            await Task.Delay(45, token);

        var raw = await CopyAsync(window, change.Sequence, spreadsheet, screenshot, token);
        if (office && raw is { Files.Length: 0 } && (raw.Html is null || !raw.Named.Any(f => f.Name == RtfFormat)))
        {
            await Task.Delay(75, token);
            raw = await CopyAsync(window, change.Sequence, spreadsheet, screenshot, token);
        }
        if (raw is null || change.Sequence != GetClipboardSequenceNumber())
            return null;

        string? html = raw.Html is null ? null : CfHtmlCodec.Decode(raw.Html);
        string plain = raw.Text is null ? "" : Win32ClipboardCodecs.DecodeText(raw.Text);
        if (plain.Length == 0 && html is not null)
            plain = ContentPolicy.HtmlText(CfHtmlCodec.GetFragment(html));
        if (plain.Length == 0 && raw.Named.FirstOrDefault(f => f.Name.Equals(RtfFormat, StringComparison.OrdinalIgnoreCase)) is { } rtf)
            plain = Win32ClipboardCodecs.ReadRtfText(rtf.Bytes.ToArray()) ?? "";
        var image = raw.Encoded ?? (raw.DibV5 is null ? null : Win32ClipboardCodecs.DibToPng(raw.DibV5)) ??
            (raw.Dib is null ? null : Win32ClipboardCodecs.DibToPng(raw.Dib));

        return change.Sequence == GetClipboardSequenceNumber()
            ? new ClipboardSnapshot(change.Sequence, plain, html, raw.Files, image ?? [], raw.Named, source.Item1, source.Item2)
                { SourceProcessId = source.Item3 }
            : null;
    }

    private async Task<RawSnapshot?> CopyAsync(nint window, uint sequence, bool spreadsheet, bool screenshot, CancellationToken token)
    {
        if (!await OpenAsync(window, sequence, token))
            return null;
        try
        {
            if (GetClipboardSequenceNumber() != sequence)
                return null;
            var formats = Enumerate();
            uint marker = FormatId(SelfMarker);
            if (PrivateNames.Any(name => formats.Contains(FormatId(name))) || IsDisabled(formats, History) ||
                (formats.Contains(marker) && CopyGlobal(marker, 128) is { } selfWrite && selfWrite.AsSpan().StartsWith(SelfMarkerPrefix)))
                return null;

            string[] files = formats.Contains(DropFiles) &&
                Native.GetClipboardData(DropFiles) is var handle && handle != 0
                    ? Win32ClipboardCodecs.ReadDropFiles(handle) : [];
            // SnowShot can add a temporary file as a second representation of the screenshot.
            if (files.Length != 0 && !(screenshot && files.Length == 1))
                return GetClipboardSequenceNumber() == sequence ? new(files, null, [], null, null, null, null) : null;

            byte[]? html = formats.Contains(FormatId(HtmlFormat)) ? CopyGlobal(FormatId(HtmlFormat), MaxTextBytes) : null;
            byte[]? encoded = ReadEncodedImage(formats);
            byte[]? dibV5 = null, dib = null;
            if (encoded is null)
            {
                if (formats.Contains(DibV5))
                    dibV5 = CopyGlobal(DibV5, ClipboardImages.MaximumBytes);
                if (dibV5 is null && (formats.Contains(Dib) || formats.Contains(Bitmap)))
                    dib = CopyGlobal(Dib, ClipboardImages.MaximumBytes);
            }
            byte[]? text = Native.IsClipboardFormatAvailable(UnicodeText) ? CopyGlobal(UnicodeText, MaxTextBytes) : null;
            var named = CopyNamedFormats(formats, spreadsheet && (html is not null || formats.Contains(FormatId(RtfFormat))));
            return GetClipboardSequenceNumber() == sequence ? new(files, html, named, encoded, dib, dibV5, text) : null;
        }
        finally { Native.CloseClipboard(); }
    }

    private List<ClipboardFormat> CopyNamedFormats(List<uint> formats, bool spreadsheetCompanions)
    {
        var named = new List<ClipboardFormat>();
        int total = 0;
        // Give RTF priority in the budget while preserving the source order in the stored list.
        uint rtfId = FormatId(RtfFormat);
        var bytesByFormat = new Dictionary<uint, ClipboardFormat>();
        foreach (uint format in formats.OrderBy(id => id == rtfId ? 0 : 1))
        {
            if (format != rtfId && !spreadsheetCompanions)
                continue;
            string? name = StandardRichFormats.Contains(format)
                ? RichClipboardFormats.WindowsStandardFormatPrefix + format
                : format >= FirstRegistered ? FormatName(format) : null;
            if (name is null || !AllowedNamed(name))
                continue;
            if (CopyGlobal(format, Math.Min(MaxNamedTotal - total, MaxNamedBytes)) is { Length: > 0 } bytes)
            {
                bytesByFormat.Add(format, new(name, bytes));
                total += bytes.Length;
                if (bytesByFormat.Count == 12 || total == MaxNamedTotal)
                    break;
            }
        }
        foreach (uint format in formats)
            if (bytesByFormat.TryGetValue(format, out var value))
                named.Add(value);
        return named;
    }

    private static byte[]? ReadEncodedImage(List<uint> formats)
    {
        var candidates = formats.Where(id => id >= FirstRegistered)
            .Select(id => (Id: id, Extension: EncodedExtension(FormatName(id))))
            .Where(candidate => candidate.Extension is not null)
            .OrderBy(candidate => candidate.Extension == "gif" ? 0 : candidate.Extension == "webp" ? 1 : 2);
        foreach (var candidate in candidates)
        {
            if (CopyGlobal(candidate.Id, ClipboardImages.MaximumBytes) is { } bytes &&
                ClipboardImages.Extension(bytes) is { } extension &&
                Win32ClipboardCodecs.ValidEncodedDimensions(bytes, extension))
                return bytes;
        }
        return null;
    }

    private List<NativeFormat> BuildFormats(ClipboardSnapshot payload)
    {
        var formats = new Dictionary<uint, NativeFormat>();
        void Add(uint id, ReadOnlyMemory<byte> data)
        {
            if (!data.IsEmpty)
                formats.TryAdd(id, new(id, data));
        }

        if (payload.Html is { } html)
        {
            Add(FormatId(HtmlFormat), CfHtmlCodec.Encode(html));
            var (_, embedded) = RichClipboardFormats.Unpack(html);
            foreach (var format in embedded)
                AddNamed(format);
        }
        foreach (var format in payload.Formats ?? [])
            AddNamed(format);
        if (!payload.Image.IsEmpty)
        {
            string extension = ClipboardImages.Extension(payload.Image.Span) ??
                throw new InvalidDataException("Unsupported encoded clipboard image.");
            if (payload.Image.Length > ClipboardImages.MaximumBytes)
                throw new InvalidDataException("The clipboard image exceeds the supported size.");
            // The encoded record carries the original bytes, including animation. Bitmap consumers
            // get a first-frame DIB when Windows has a decoder for the file type.
            string name = extension == "jpg" ? "JPEG" : extension.ToUpperInvariant();
            Add(FormatId(name), payload.Image);
            if (Win32ClipboardCodecs.EncodeDibs(payload.Image, extension) is { } native)
            {
                Add(DibV5, native.DibV5);
                Add(Dib, native.Dib);
            }
        }
        if (payload.Files is { Count: > 0 } files)
            Add(DropFiles, Win32ClipboardCodecs.EncodeDropFiles(files));
        if (payload.Text.Length != 0 || payload.Html is not null || (payload.Image.IsEmpty && payload.Files is not { Count: > 0 }))
            Add(UnicodeText, Encoding.Unicode.GetBytes(payload.Text + '\0'));
        return [.. formats.Values];

        void AddNamed(ClipboardFormat format)
        {
            if (format.Name.StartsWith(RichClipboardFormats.WindowsStandardFormatPrefix, StringComparison.Ordinal))
            {
                if (uint.TryParse(format.Name.AsSpan(RichClipboardFormats.WindowsStandardFormatPrefix.Length), out uint standard) &&
                    StandardRichFormats.Contains(standard))
                    Add(standard, format.Bytes);
            }
            else if (AllowedNamed(format.Name))
                Add(FormatId(format.Name), format.Bytes);
        }
    }

    private List<NativeFormat> ReadForRestore()
    {
        var ids = Enumerate();
        var result = new List<NativeFormat>();
        bool hasDib = ids.Contains(Dib) || ids.Contains(DibV5);
        int remaining = MaxTransientBytes;
        foreach (uint id in ids)
        {
            // CF_BITMAP is a GDI handle; Windows can synthesize it from the preserved DIB.
            if (id == Bitmap && hasDib)
                continue;
            // OLE owns this marker. Recreating it would advertise a stale data object.
            string? name = id >= FirstRegistered ? FormatName(id) : null;
            if (string.Equals(name, OleDataObject, StringComparison.OrdinalIgnoreCase))
                continue;
            uint restoreId = id == Bitmap ? Dib : id;
            if (restoreId < FirstRegistered && !StandardRichFormats.Contains(restoreId) &&
                restoreId is not (Dib or DibV5 or UnicodeText or DropFiles or 1 or 7 or 16))
                throw new IOException("The existing clipboard format cannot be restored safely.");
            if (id >= FirstRegistered && !SafeForTransient(name))
                throw new IOException("The existing clipboard format cannot be restored safely.");
            if (CopyGlobal(restoreId, remaining) is not { } bytes)
                throw new IOException("The existing clipboard payload could not be saved for restoration.");
            result.Add(new(restoreId, bytes));
            remaining -= bytes.Length;
        }
        return result;
    }

    private static bool SafeForTransient(string? name) =>
        name is not null && (EncodedExtension(name) is not null || name.Equals(HtmlFormat, StringComparison.OrdinalIgnoreCase) ||
            PrivateNames.Contains(name, StringComparer.OrdinalIgnoreCase) || name.Equals(History, StringComparison.OrdinalIgnoreCase) ||
            name.Equals(Cloud, StringComparison.OrdinalIgnoreCase) || name.Equals(SelfMarker, StringComparison.OrdinalIgnoreCase) ||
            AllowedNamed(name));

    private async Task<uint?> PublishAsync(nint window, List<NativeFormat> formats, uint? expectedSequence, CancellationToken token, bool markSelf = true)
    {
        var allocations = new List<(uint Format, nint Memory)>(formats.Count + 1);
        try
        {
            foreach (var format in formats)
            {
                if (format.Id != FormatId(SelfMarker))
                    allocations.Add((format.Id, Allocate(format.Bytes.Span)));
            }
            if (markSelf && formats.Count != 0)
                allocations.Add((FormatId(SelfMarker), Allocate(signature)));

            if (!await OpenAsync(window, expectedSequence, token))
                return null;
            int error = 0;
            uint sequence;
            try
            {
                if (expectedSequence is { } expected && expected != GetClipboardSequenceNumber())
                    return null;
                token.ThrowIfCancellationRequested();
                if (!Native.EmptyClipboard())
                    throw new Win32Exception();
                for (int i = 0; i < allocations.Count; i++)
                {
                    var (id, memory) = allocations[i];
                    if (Native.SetClipboardData(id, memory) != 0)
                        allocations[i] = (id, 0);
                    else if (error == 0)
                    {
                        error = Marshal.GetLastWin32Error();
                        if (error == 0)
                            error = 31;
                    }
                }
                sequence = GetClipboardSequenceNumber();
            }
            finally { Native.CloseClipboard(); }
            // CloseClipboard synthesizes companion formats (e.g. CF_TEXT for CF_UNICODETEXT)
            // and advances the sequence. Only adopt that receipt while our HWND still owns it.
            // Keep this on the owner STA with no await between closing and checking ownership.
            uint committed = GetClipboardSequenceNumber();
            if (GetClipboardOwner() == window) sequence = committed;
            selfSequence = markSelf ? sequence : null;
            if (error != 0)
                throw new Win32Exception(error, "Some clipboard formats could not be published.");
            return sequence;
        }
        finally
        {
            foreach (var (_, memory) in allocations)
                if (memory != 0)
                    Native.GlobalFree(memory);
        }
    }

    private static async Task<bool> OpenAsync(nint window, uint? expectedSequence, CancellationToken token)
    {
        for (int attempt = 0; attempt < 7; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (expectedSequence is { } expected && expected != GetClipboardSequenceNumber())
                return false;
            if (Native.OpenClipboard(window))
                return true;
            if (attempt < 6)
                await Task.Delay(8 * (attempt + 1), token);
        }
        return false;
    }

    private static List<uint> Enumerate()
    {
        var formats = new List<uint>();
        for (uint id = Native.EnumClipboardFormats(0); id != 0; id = Native.EnumClipboardFormats(id))
            formats.Add(id);
        if (Marshal.GetLastWin32Error() != 0)
            throw new Win32Exception();
        return formats;
    }

    private static byte[]? CopyGlobal(uint format, int maximum)
    {
        nint handle = Native.GetClipboardData(format);
        return handle == 0 ? null : CopyMemory(handle, maximum);
    }

    private static byte[]? CopyMemory(nint handle, int maximum)
    {
        nuint size = Native.GlobalSize(handle);
        if (size == 0 || size > (nuint)maximum)
            return null;
        nint memory = Native.GlobalLock(handle);
        if (memory == 0)
            return null;
        try
        {
            var bytes = new byte[(int)size];
            Marshal.Copy(memory, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { Native.GlobalUnlock(handle); }
    }

    private static nint Allocate(ReadOnlySpan<byte> bytes)
    {
        nint handle = Native.GlobalAlloc(0x0042, (nuint)Math.Max(bytes.Length, 1)); // GMEM_MOVEABLE | GMEM_ZEROINIT
        if (handle == 0)
            throw new Win32Exception();
        nint memory = Native.GlobalLock(handle);
        if (memory == 0)
        {
            int error = Marshal.GetLastWin32Error();
            Native.GlobalFree(handle);
            throw new Win32Exception(error);
        }
        try
        {
            var data = bytes.ToArray();
            Marshal.Copy(data, 0, memory, data.Length);
        }
        catch
        {
            Native.GlobalUnlock(handle);
            Native.GlobalFree(handle);
            throw;
        }
        Native.GlobalUnlock(handle);
        return handle;
    }

    private uint FormatId(string name)
    {
        if (formatIds.TryGetValue(name, out uint id))
            return id;
        id = Native.RegisterClipboardFormat(name);
        if (id == 0)
            throw new Win32Exception();
        formatIds.Add(name, id);
        return id;
    }

    private static string? FormatName(uint id)
    {
        var buffer = new StringBuilder(256);
        return Native.GetClipboardFormatName(id, buffer, buffer.Capacity) > 0 ? buffer.ToString() : null;
    }

    private bool IsDisabled(List<uint> formats, string name)
    {
        uint id = FormatId(name);
        return formats.Contains(id) && CopyGlobal(id, 64) is { Length: >= 4 } data &&
            BinaryPrimitives.ReadUInt32LittleEndian(data) == 0;
    }

    private static string? EncodedExtension(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "gif" or "animated gif" or "image/gif" => "gif",
        "png" or "image/png" => "png",
        "jpeg" or "jpg" or "jfif" or "image/jpeg" or "image/jpg" => "jpg",
        "webp" or "image/webp" => "webp",
        "bmp" or "bitmap" or "image/bmp" or "image/x-ms-bmp" => "bmp",
        _ => null
    };

    internal static bool AllowedNamed(string name) =>
        name.Length is > 0 and <= 255 && !name.Contains('\0') && !string.IsNullOrWhiteSpace(name) &&
        AllowedTrimmedName(name.Trim());

    private static bool AllowedTrimmedName(string name) =>
        !name.Equals(HtmlFormat, StringComparison.OrdinalIgnoreCase) && EncodedExtension(name) is null &&
        !name.Equals(SelfMarker, StringComparison.OrdinalIgnoreCase) && !PrivateNames.Contains(name, StringComparer.OrdinalIgnoreCase) &&
        !name.Equals(History, StringComparison.OrdinalIgnoreCase) && !name.Equals(Cloud, StringComparison.OrdinalIgnoreCase) &&
        !InternalNames.Contains(name, StringComparer.OrdinalIgnoreCase) &&
        !name.Equals("Native", StringComparison.OrdinalIgnoreCase) && !name.Equals("ObjectLink", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals("OwnerLink", StringComparison.OrdinalIgnoreCase) &&
        !UnsafeNamedParts.Any(part => name.Contains(part, StringComparison.OrdinalIgnoreCase));

    private static bool IsSpreadsheetSource(string source) =>
        new[] { "excel", "et.exe", "wps", "spreadsheet", "calc", "numbers", "soffice", "libreoffice" }
            .Any(part => source.Contains(part, StringComparison.OrdinalIgnoreCase));

    private static bool IsOfficeSource(string source) =>
        new[] { "wps", "winword", "excel", "powerpnt", "onenote", "outlook", "soffice", "libreoffice", "et.exe" }
            .Any(part => source.Contains(part, StringComparison.OrdinalIgnoreCase));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposing, 1) == 0)
        {
            var window = await ready.Task.ConfigureAwait(false);
            window.Stop();
        }
        await stopped.Task.ConfigureAwait(false);
    }

    private sealed record NativeFormat(uint Id, ReadOnlyMemory<byte> Bytes);
    private sealed record RawSnapshot(string[] Files, byte[]? Html, List<ClipboardFormat> Named, byte[]? Encoded,
        byte[]? Dib, byte[]? DibV5, byte[]? Text);

    private sealed class TransientWrite(Win32ClipboardPort owner, uint sequence, List<NativeFormat> original) : ITransientClipboardWrite
    {
        public uint Sequence => sequence;
        public Task RestoreIfCurrentAsync() => owner.InvokeAsync(
            (window, token) => owner.PublishAsync(window.Handle, original, sequence, token), CancellationToken.None);
    }

    private static class Native
    {
        [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool OpenClipboard(nint window);
        [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseClipboard();
        [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool EmptyClipboard();
        [DllImport("user32.dll", SetLastError = true)]
        internal static extern nint SetClipboardData(uint format, nint handle);
        [DllImport("user32.dll", SetLastError = true)]
        internal static extern nint GetClipboardData(uint format);
        [DllImport("user32.dll", SetLastError = true)]
        internal static extern uint EnumClipboardFormats(uint format);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern uint RegisterClipboardFormat(string name);
        [DllImport("user32.dll", EntryPoint = "GetClipboardFormatNameW", CharSet = CharSet.Unicode)]
        internal static extern int GetClipboardFormatName(uint format, StringBuilder name, int length);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern nint GlobalAlloc(uint flags, nuint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern nint GlobalLock(nint handle);
        [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GlobalUnlock(nint handle);
        [DllImport("kernel32.dll")]
        internal static extern nuint GlobalSize(nint handle);
        [DllImport("kernel32.dll")]
        internal static extern nint GlobalFree(nint handle);
    }
}
