using System.Text;
using System.Text.Json;
using YequToolCollection.Features.Clipboard.Core;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class CorePolicyTests
{
    [Theory]
    [InlineData(" https://example.com/a ", ClipboardContentType.Url)]
    [InlineData("custom-proto://hello", ClipboardContentType.Url)]
    [InlineData("text with :// separator", ClipboardContentType.Text)]
    [InlineData("const a = 10;", ClipboardContentType.Code)]
    [InlineData("{\"name\":true}", ClipboardContentType.Code)]
    [InlineData("ordinary text", ClipboardContentType.Text)]
    public void Classifies_text_using_Tier_rules(string input, ClipboardContentType expected) =>
        Assert.Equal(expected, ContentPolicy.ClassifyText(input));

    [Fact]
    public void Classifies_native_capture_respecting_file_and_rich_toggles()
    {
        Assert.Equal(ClipboardContentType.Image, ContentPolicy.Classify(new(0, Files: ["foo.gif"]), false, false));
        Assert.Null(ContentPolicy.Classify(new(0, Files: ["archive.zip"]), false, false));
        Assert.Equal(ClipboardContentType.Video, ContentPolicy.Classify(new(0, Files: ["video.webm"]), true, false));
        Assert.Equal(ClipboardContentType.File, ContentPolicy.Classify(new(0, Files: ["video.webm", "photo.gif"]), true, true));
        Assert.Equal(ClipboardContentType.Image, ContentPolicy.Classify(new(0, Html: """<img src="pic.png">"""), false, true));
        Assert.Equal(ClipboardContentType.RichText, ContentPolicy.Classify(new(0, "text", "<b>text</b>"), false, true));
        Assert.Equal(ClipboardContentType.Text, ContentPolicy.Classify(new(0, "text", "<b>text</b>"), false, false));
        Assert.Equal(ClipboardContentType.RichText, ContentPolicy.Classify(new(0, "text", Formats: [new("Rich Text Format", @"{\rtf1 text}"u8.ToArray())]), false, true));
        Assert.Equal(ClipboardContentType.Text, ContentPolicy.Classify(new(0, "text", Formats: [new("Rich Text Format", new byte[] { 1 })]), false, true));
    }

    [Fact]
    public void File_drops_take_priority_and_disabled_file_capture_ignores_companion_formats()
    {
        var file = new ClipboardSnapshot(0, "report.txt", "<b>report.txt</b>", ["report.txt"], new byte[] { 1 },
            [new("Shell Object Offsets", new byte[] { 1 })], "explorer.exe");
        Assert.Equal(ClipboardContentType.File, ContentPolicy.Classify(file, true, true));
        Assert.Null(ContentPolicy.Classify(file, false, true));
        Assert.Equal(ClipboardContentType.Image, ContentPolicy.Classify(file with { Files = ["photo.png"] }, false, true));
        Assert.Null(ContentPolicy.Classify(file with { Files = ["photo.png", "report.txt"] }, false, true));
    }

    [Fact]
    public void Registered_metadata_and_empty_html_do_not_create_rich_text()
    {
        var snapshot = new ClipboardSnapshot(0, "ordinary text", "<html><body>&nbsp;<!--empty--></body></html>", Formats:
            [new("Chromium internal source RFH token", new byte[] { 1 }), new("Chromium internal source URL", new byte[] { 2 })],
            SourceApp: "Antigravity.exe");
        Assert.Equal(ClipboardContentType.Text, ContentPolicy.Classify(snapshot, false, true));
        Assert.Null(ContentPolicy.Classify(snapshot with { Text = "" }, false, true));
        Assert.Equal(ClipboardContentType.RichText,
            ContentPolicy.Classify(snapshot with { Html = "<b>ordinary text</b>" }, false, true));
    }

    [Fact]
    public void Preview_truncation_counts_scalars_and_leaves_input_payload_intact()
    {
        string input = string.Concat(Enumerable.Repeat("😀", 501));
        var preview = ContentPolicy.Preview(ClipboardContentType.Text, input);
        Assert.Equal(500, preview.EnumerateRunes().Count());
        Assert.EndsWith("...", preview);
        Assert.Equal(input[..994] + "...", preview);
        Assert.Equal(input[..1000], ContentPolicy.TruncatePreview(input[..1000]));
        Assert.Equal("·a→", ContentPolicy.Preview(ClipboardContentType.Text, " a\t"));
        Assert.Equal("你好", ContentPolicy.Preview(ClipboardContentType.RichText, "", "<b>你好</b>"));
    }

    [Fact]
    public void Auto_tags_only_configured_sensitive_text_and_ignores_bad_rules()
    {
        var settings = new AppSettings(new Dictionary<string, string>
        {
            ["app.privacy_auto_tag_sensitive"] = "true",
            ["app.privacy_protection_kinds"] = "email",
            ["app.privacy_protection_custom_rules"] = "[\ninternal-[0-9]+"
        });
        Assert.Equal(new[] { "sensitive" }, TagPolicy.AutoTag(new() { Content = "my email is test@example.com" }, settings).Tags);
        Assert.Equal(new[] { "sensitive" }, TagPolicy.AutoTag(new() { Content = "internal-42" }, settings).Tags);
        Assert.Empty(TagPolicy.AutoTag(new() { Content = "16800000000" }, settings).Tags);
        Assert.True(TagPolicy.ContainsSensitiveInfo("13800138000", ["phone"], []));
        Assert.True(TagPolicy.ContainsSensitiveInfo("11010519491231002X", ["idcard"], []));
        Assert.True(TagPolicy.ContainsSensitiveInfo("token = abcdefghijk123456789", ["secret"], []));
        Assert.True(TagPolicy.ContainsSensitiveInfo("Strong!Pass2", ["password"], []));
        Assert.False(TagPolicy.ContainsSensitiveInfo("data:internal-42", [], ["internal"]));
        Assert.True(TagPolicy.IsSensitive(["SENSITIVE"]));
        Assert.True(TagPolicy.IsSensitive(["密码"]));
        Assert.True(TagPolicy.IsSensitive(["PASSWORD"]));
        Assert.False(TagPolicy.IsSensitive(["ſensitive"]));
    }

    [Fact]
    public void Search_scores_exact_substring_pinyin_and_bounded_subsequence()
    {
        Assert.Equal(4, SearchPolicy.FuzzyScore(" 模板 ", "模板", true));
        Assert.Equal(3, SearchPolicy.FuzzyScore("回帖模板", "模板", true));
        Assert.Equal(2, SearchPolicy.FuzzyScore("回帖模板", "mb", true));
        Assert.Equal(2, SearchPolicy.FuzzyScore("拼音", "pinyin", true));
        Assert.Equal(0, SearchPolicy.FuzzyScore("拼音", "pinyin", false));
        Assert.Equal(1, SearchPolicy.FuzzyScore("a-b", "ab", true));
        Assert.Equal(0, SearchPolicy.FuzzyScore("a         b", "ab", true));
        Assert.Equal(new ParsedSearchQuery("客户", SearchScope.Tag), ParsedSearchQuery.Parse(" TAG: 客户 "));
        Assert.Equal(new ParsedSearchQuery("", SearchScope.Note), ParsedSearchQuery.Parse("note:"));
    }

    [Fact]
    public void Per_app_settings_keep_the_Tier_JSON_shape_and_unknown_fields()
    {
        const string source = """{"id":"test","enabled":false,"appName":"Editor","appPath":"Editor.exe","action":"ignore","contentTypes":["text","rich_text"],"cleanupRules":"","future":{"weight":12}}""";
        var policy = JsonSerializer.Deserialize<PerAppPolicy>(source)!;
        Assert.Equal(new[] { ClipboardContentType.Text, ClipboardContentType.RichText }, policy.ContentTypes);
        using var serialized = JsonDocument.Parse(JsonSerializer.Serialize(policy with { Enabled = true }));
        Assert.True(serialized.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal("rich_text", serialized.RootElement.GetProperty("contentTypes")[1].GetString());
        Assert.Equal(12, serialized.RootElement.GetProperty("future").GetProperty("weight").GetInt32());
    }

    [Fact]
    public void Capture_cleanup_runs_per_app_rules_before_global_rules_and_auto_tags()
    {
        var settings = new AppSettings(new Dictionary<string, string>
        {
            ["app.app_cleanup_policies"] = """
                [{"appName":"Ignored.exe","action":"ignore","contentTypes":["text"]},
                 {"appPath":"Editor.exe","cleanupRules":"^prefix: => "}]
                """,
            ["app.cleanup_rules"] = "# action: ignore\n^skip =>\n^alias$ => test@example.com",
            ["app.privacy_auto_tag_sensitive"] = "true",
            ["app.privacy_protection_kinds"] = "email"
        });
        Assert.Null(CapturePolicy.Apply(new() { ContentType = ClipboardContentType.Image, SourceApp = "Ignored" }, settings));
        Assert.Null(CapturePolicy.Apply(new() { Content = "prefix:skip", SourceAppPath = @"C:\Editor.exe" }, settings));
        var captured = CapturePolicy.Apply(new() { Content = "prefix:alias", SourceAppPath = @"C:\Editor.exe" }, settings);
        Assert.NotNull(captured);
        Assert.Equal("test@example.com", captured.Content);
        Assert.Equal(new[] { "sensitive" }, captured.Tags);
    }

    [Fact]
    public void Named_rich_formats_preserve_order_opaque_bytes_and_independent_image_marker()
    {
        const string html = "<!--StartFragment--><p>中文</p><!--EndFragment--><!--TIEZ_RICH_IMAGE:data:image/gif;base64,AQ==-->";
        var a = new ClipboardFormat("Rich Text Format", "{\\rtf1 example}"u8.ToArray());
        var b = new ClipboardFormat(RichClipboardFormats.WindowsStandardFormatPrefix + "8", new byte[] { 0, 3, 255, 10 });
        var stored = RichClipboardFormats.Pack(html, [a, b]);
        var (content, formats) = RichClipboardFormats.Unpack(stored);
        Assert.Equal(html, content);
        Assert.Equal(new[] { a.Name, b.Name }, formats.Select(format => format.Name));
        Assert.Equal(a.Bytes.ToArray(), formats[0].Bytes.ToArray());
        Assert.Equal(b.Bytes.ToArray(), formats[1].Bytes.ToArray());
        string malformed = html + "<!--TIEZ_RICH_FORMATS:malformed-->";
        Assert.Equal(malformed, RichClipboardFormats.Unpack(malformed).Html);
        Assert.Empty(RichClipboardFormats.Unpack(malformed).Formats);
    }

    [Fact]
    public void Web_link_parser_extracts_baidu_share_bare_www_and_balanced_urls()
    {
        const string baiduSpaced = "通过网盘分享的文件: 怪物替换\n链接: https://pan.baidu.com/s/1GrKl-Sb-g7L_MJ53fJxQFg?pwd=wctq 提取码: wctq";
        var baidu = Assert.Single(WebLinkParser.FindLinks(baiduSpaced));
        Assert.Equal("https://pan.baidu.com/s/1GrKl-Sb-g7L_MJ53fJxQFg?pwd=wctq", baidu.RawText);
        Assert.Equal("https://pan.baidu.com/s/1GrKl-Sb-g7L_MJ53fJxQFg?pwd=wctq", baidu.Url);

        foreach (string compact in new[] { "链接:https://pan.baidu.com/s/abc?pwd=1234", "链接：https://pan.baidu.com/s/abc" })
        {
            var hit = Assert.Single(WebLinkParser.FindLinks(compact));
            Assert.StartsWith("https://pan.baidu.com/s/", hit.RawText);
        }

        var local = Assert.Single(WebLinkParser.FindLinks("open http://localhost:3001 now"));
        Assert.Equal("http://localhost:3001", local.RawText);
        Assert.Equal("http://localhost:3001/", local.Url);

        var bareWww = Assert.Single(WebLinkParser.FindLinks("visit www.example.com/path."));
        Assert.Equal("www.example.com/path", bareWww.RawText);
        Assert.Equal("https://www.example.com/path", bareWww.Url);

        var multi = WebLinkParser.FindLinks("first https://example.com/a., and (https://en.wikipedia.org/wiki/Foo_(bar))");
        Assert.Equal(2, multi.Count);
        Assert.Equal("https://example.com/a", multi[0].RawText);
        Assert.Equal("https://en.wikipedia.org/wiki/Foo_(bar)", multi[1].RawText);

        Assert.Null(WebLinkParser.ToWebUrl("ftp://example.com"));
        Assert.Null(WebLinkParser.ToWebUrl("https:///bad"));
        Assert.Null(WebLinkParser.ToWebUrl(@"https://example.com\bad"));
        Assert.Null(WebLinkParser.ToWebUrl("https://example.com/a b"));
    }
}
