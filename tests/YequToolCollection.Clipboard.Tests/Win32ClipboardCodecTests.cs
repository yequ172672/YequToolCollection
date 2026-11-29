using System.Runtime.InteropServices;
using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Imaging;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

[Collection(WindowsDesktopCollection.Name)]
public sealed class Win32ClipboardCodecTests
{
    [Theory]
    [InlineData("DataObject", false)]
    [InlineData("dataobject", false)]
    [InlineData("DataObjectAttributes", false)]
    [InlineData("DataObjectAttributesRequiringElevation", false)]
    [InlineData("Shell Object Offsets", false)]
    [InlineData("AsyncFlag", false)]
    [InlineData("FileNameW", false)]
    [InlineData("ZoneIdentifier", false)]
    [InlineData("Ole Private Data", false)]
    [InlineData("Preferred DropEffect", false)]
    [InlineData("SnowShotScreenshotPlacement", false)]
    [InlineData("SnowShotScreenshotAppearance", false)]
    [InlineData("Chromium internal source RFH token", false)]
    [InlineData("Chromium internal source URL", false)]
    [InlineData("HTML Format", false)]
    [InlineData("PNG", false)]
    [InlineData("Animated GIF", false)]
    [InlineData("CanUploadToCloudClipboard", false)]
    [InlineData("Rich Text Format", true)]
    [InlineData("Biff12", true)]
    public void Ole_and_clipboard_policy_markers_are_not_rich_payloads(string format, bool allowed) =>
        Assert.Equal(allowed, Win32ClipboardPort.AllowedNamed(format));

    [Fact]
    public void CfHtml_offsets_count_utf8_bytes_and_strip_both_tier_markers()
    {
        const string fragment = "  😀<em>中文</em>  ";
        string html = "<html><head><title>前</title></head><body>上下文<!--StartFragment-->" + fragment +
            "<!--TIEZ_RICH_IMAGE:data:image/png;base64,c29tZQ==--><!--EndFragment-->τέλος</body></html>";
        html = RichClipboardFormats.Pack(html, [new("Rich Text Format", new byte[] { 1, 0, 255 })]);

        byte[] native = CfHtmlCodec.Encode(html);
        string output = Encoding.UTF8.GetString(native);
        int Offset(string name) => int.Parse(Regex.Match(output, name + @":(\d+)").Groups[1].Value);
        int start = Offset("StartHTML"), end = Offset("EndHTML");
        int fragmentStart = Offset("StartFragment"), fragmentEnd = Offset("EndFragment");
        Assert.Equal("<html>", Encoding.UTF8.GetString(native[start..(start + 6)]));
        Assert.Equal(fragment, Encoding.UTF8.GetString(native[fragmentStart..fragmentEnd]));
        Assert.True(fragmentStart > output.IndexOf(fragment, StringComparison.Ordinal));
        Assert.Equal(native.Length - 1, end);
        Assert.Equal(0, native[end]);
        Assert.DoesNotContain("TIEZ_RICH_", output);
        Assert.Contains("上下文<!--StartFragment-->", CfHtmlCodec.Decode(native));
        Assert.Equal(fragment, CfHtmlCodec.GetFragment(Assert.IsType<string>(CfHtmlCodec.Decode(native))));
    }

    [Fact]
    public void CfHtml_decode_recovers_boundary_from_offsets_and_preserves_tier_trailer()
    {
        const string before = "<html><body>ก่อน";
        const string selection = "😀剪";
        const string after = "外</body></html>";
        const string marker = "\n<!--TIEZ_RICH_IMAGE:C:\\profile\\attachments\\img_1.gif-->";
        string Header(int htmlStart, int htmlEnd, int start, int end) =>
            FormattableString.Invariant($"Version:0.9\nStartHTML:{htmlStart:D8}\nEndHTML:{htmlEnd:D8}\nStartFragment:{start:D8}\nEndFragment:{end:D8}\n");
        int htmlStart = Header(0, 0, 0, 0).Length;
        int fragmentStart = htmlStart + Encoding.UTF8.GetByteCount(before);
        int fragmentEnd = fragmentStart + Encoding.UTF8.GetByteCount(selection);
        int htmlEnd = fragmentEnd + Encoding.UTF8.GetByteCount(after);
        byte[] native = Encoding.UTF8.GetBytes(Header(htmlStart, htmlEnd, fragmentStart, fragmentEnd) +
            before + selection + after + marker + '\0');

        string result = Assert.IsType<string>(CfHtmlCodec.Decode(native));
        Assert.Equal(before + "<!--StartFragment-->" + selection + "<!--EndFragment-->" + after + marker, result);
        Assert.Equal(selection, CfHtmlCodec.GetFragment(result));
    }

    [Fact]
    public void Tier_markers_round_trip_format_names_and_opaque_bytes_independently()
    {
        const string html = "<b>你好</b><!--TIEZ_RICH_IMAGE:opaque fallback-->";
        ClipboardFormat[] inputs =
        [
            new("Rich Text Format", new byte[] { 123, 92, 0, 255, 125 }),
            new("Biff12", new byte[] { 0, 2, 4, 8 }),
            new(RichClipboardFormats.WindowsStandardFormatPrefix + "12", new byte[] { 9 })
        ];
        string stored = RichClipboardFormats.Pack(html, inputs);
        var (body, formats) = RichClipboardFormats.Unpack(stored);
        Assert.Equal(html, body);
        Assert.Equal("opaque fallback", Assert.Single(RichClipboardFormats.ImageFallbacks(body)));
        Assert.Equal(inputs.Select(input => input.Name), formats.Select(format => format.Name));
        Assert.Equal(inputs.Select(input => Convert.ToHexString(input.Bytes.Span)),
            formats.Select(format => Convert.ToHexString(format.Bytes.Span)));
        const string opaque = "<p>old</p><!--TIEZ_RICH_FORMATS:malformed!-->";
        Assert.Equal(opaque, RichClipboardFormats.Unpack(opaque).Html);
        Assert.Equal("<p>old</p>", CfHtmlCodec.StripTierMarkers(opaque));
    }

    [Theory]
    [InlineData(PasteMethod.Auto, "ConsoleWindowClass", "conhost.exe", PasteMethod.CtrlShiftV)]
    [InlineData(PasteMethod.Auto, "CASCADIA_HOSTING_WINDOW_CLASS", "terminal.exe", PasteMethod.CtrlShiftV)]
    [InlineData(PasteMethod.Auto, "ApplicationFrameWindow", @"C:\WindowsTerminal.exe", PasteMethod.CtrlShiftV)]
    [InlineData(PasteMethod.Auto, "Chrome_WidgetWin_1", "msedge.exe", PasteMethod.CtrlV)]
    [InlineData(PasteMethod.Auto, "QtWindow", "Telegram.exe", PasteMethod.CtrlV)]
    [InlineData(PasteMethod.Auto, "mintty", "mintty.exe", PasteMethod.ShiftInsert)]
    [InlineData(PasteMethod.Auto, null, null, PasteMethod.ShiftInsert)]
    [InlineData(PasteMethod.CtrlV, "ConsoleWindowClass", "conhost.exe", PasteMethod.CtrlV)]
    [InlineData(PasteMethod.GameMode, "Chrome_WidgetWin_1", "chrome.exe", PasteMethod.GameMode)]
    public void Resolves_paste_chord_like_Tier(PasteMethod configured, string? window, string? executable, PasteMethod expected) =>
        Assert.Equal(expected, PasteTargetPolicy.Resolve(configured, window, executable));

    [Theory]
    [InlineData(PasteMethod.Auto, "QtWindow", PasteMethod.CtrlV)]
    [InlineData(PasteMethod.Auto, "Chrome_WidgetWin_1", PasteMethod.CtrlV)]
    [InlineData(PasteMethod.Auto, "ConsoleWindowClass", PasteMethod.CtrlShiftV)]
    [InlineData(PasteMethod.ShiftInsert, "QtWindow", PasteMethod.ShiftInsert)]
    public void Image_and_file_paste_uses_ctrl_v_for_gui_targets_in_auto_mode(PasteMethod configured, string window, PasteMethod expected) =>
        Assert.Equal(expected, PasteTargetPolicy.Resolve(configured, window, null, clipboardOnly: true));

    [Fact]
    public void Native_file_drop_round_trips_unicode_paths_in_order()
    {
        string[] paths = [@"C:\Files\中文😀.gif", @"D:\Docs\a b.rtf", @"\\server\share\文.txt"];
        byte[] bytes = Win32ClipboardCodecs.EncodeDropFiles(paths);
        Assert.Equal(20, BinaryPrimitives.ReadInt32LittleEndian(bytes));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16)));
        nint memory = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, memory, bytes.Length);
            Assert.Equal(paths, Win32ClipboardCodecs.ReadDropFiles(memory));
        }
        finally { Marshal.FreeHGlobal(memory); }
    }

    [Fact]
    public async Task DibV5_preserves_alpha_and_rtf_only_derives_plain_text()
    {
        await OnSta(() =>
        {
            byte[] dib = new byte[128];
            void Put(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(offset), value);
            Put(0, 124);
            Put(4, 1);
            Put(8, unchecked((uint)-1));
            Put(12, 1 | 32u << 16);
            Put(16, 3);
            Put(20, 4);
            Put(40, 0x00FF0000);
            Put(44, 0x0000FF00);
            Put(48, 0x000000FF);
            Put(52, 0xFF000000);
            byte[] expected = [9, 17, 31, 128];
            expected.CopyTo(dib, 124);
            byte[] png = Assert.IsType<byte[]>(Win32ClipboardCodecs.DibToPng(dib));
            Assert.Equal("png", ClipboardImages.Extension(png));
            using var stream = new MemoryStream(png);
            var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var actual = new byte[4];
            decoder.Frames[0].CopyPixels(new Int32Rect(0, 0, 1, 1), actual, 4, 0);
            Assert.Equal(expected, actual);
            Assert.NotNull(Win32ClipboardCodecs.EncodeDibs(png, "png"));
            Assert.Null(Win32ClipboardCodecs.DibToPng(dib.AsSpan(0, 125)));
            Assert.Equal("Hello 世界",
                Win32ClipboardCodecs.ReadRtfText(Encoding.ASCII.GetBytes(@"{\rtf1\ansi Hello \u19990?\u30028?}")));
        });
    }

    [Theory]
    [InlineData("Alt+C", true, 1, 67)]
    [InlineData("Alt+Shift+V", true, 5, 86)]
    [InlineData("Ctrl+Alt+F11", true, 3, 122)]
    [InlineData("Control+Ctrl+A", false, 2, 0)]
    [InlineData("Win+F12", false, 8, 123)]
    public void Parses_global_chords(string chord, bool expected, uint modifiers, uint key)
    {
        Assert.Equal(expected, HotkeyChord.TryParse(chord, out var actualModifiers, out var actualKey));
        Assert.Equal(modifiers, actualModifiers);
        Assert.Equal(key, actualKey);
    }

    [Fact]
    public Task Clipboard_owner_is_hidden() => OnSta(() =>
    {
        using var owner = new ClipboardOwnerWindow();
        Assert.NotEqual(nint.Zero, owner.Handle);
        Assert.False(Win32Windows.IsWindowVisible(owner.Handle));
    });

    [Fact]
    public async Task Clipboard_STA_rejects_superseded_sequences_and_shuts_down()
    {
        await using var port = new Win32ClipboardPort();
        uint staleSequence = ClipboardOwnerWindow.GetClipboardSequenceNumber() ^ 0x80000000;
        Assert.Null(await port.ReadAsync(staleSequence).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    internal static async Task OnSta(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completion.SetResult();
            }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try { await completion.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally
        {
            if (completion.Task.IsCompleted)
                Assert.True(thread.Join(TimeSpan.FromSeconds(3)), "The native fixture thread did not exit.");
        }
    }
}
