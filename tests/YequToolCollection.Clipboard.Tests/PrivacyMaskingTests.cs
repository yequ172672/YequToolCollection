using YequToolCollection.Features.Clipboard.Core;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class PrivacyMaskingTests
{
    [Fact]
    public void Privacy_masks_tagged_entries_only_when_enabled_and_hidden()
    {
        var secret = new ClipboardEntry { Content = "secret", Tags = ["PASSWORD"] };
        var enabled = Settings(("app.privacy_protection", "true"));
        Assert.True(PrivacyMaskingPolicy.ShouldMask(secret, enabled));
        Assert.False(PrivacyMaskingPolicy.ShouldMask(secret, enabled, revealed: true));
        Assert.False(PrivacyMaskingPolicy.ShouldMask(secret with { Tags = ["work"] }, enabled));
        Assert.False(PrivacyMaskingPolicy.ShouldMask(secret, Settings(("app.privacy_protection", "false"))));
        Assert.Equal("secret", secret.Content);
    }

    [Theory]
    [InlineData("abcdefghi", ClipboardContentType.Text, 3, 3, false, "abc...ghi")]
    [InlineData("abcdefghi", ClipboardContentType.Text, -1, 2, false, "...hi")]
    [InlineData("abcdef", ClipboardContentType.Text, 20, 20, false, "ab...ef")]
    [InlineData("secret", ClipboardContentType.Text, 0, 0, false, "...")]
    [InlineData("ab", ClipboardContentType.Text, 3, 3, false, "...")]
    [InlineData("😀界秘密🌎語", ClipboardContentType.Text, 2, 2, false, "😀界...🌎語")]
    [InlineData("https://example.com/path", ClipboardContentType.Url, 1, 1, false, "https://e...h")]
    [InlineData(" user@example.org ", ClipboardContentType.Text, 1, 1, false, "u...r@example.org")]
    [InlineData(" user@example.org ", ClipboardContentType.Text, 1, 1, true, "u...r@e...g")]
    [InlineData("ab@example.org", ClipboardContentType.Text, 0, 0, true, "...@...")]
    public void Preview_matches_tier_masking_rules(string input, ClipboardContentType type, int prefix, int suffix, bool domain, string output)
    {
        Assert.Equal(output, PrivacyMaskingPolicy.FormatPreview(input, type, new(prefix, suffix, domain)));
    }

    [Fact]
    public void Settings_load_visibility_and_email_options_independently()
    {
        Assert.Equal(new(3, 3, false), PrivacyMaskingOptions.FromSettings(new AppSettings()));
        var settings = Settings(("app.sensitive_mask_prefix_visible", "5"), ("app.sensitive_mask_suffix_visible", "2"),
            ("app.sensitive_mask_email_domain", "true"));
        Assert.Equal(new(5, 2, true), PrivacyMaskingOptions.FromSettings(settings));
    }

    private static AppSettings Settings(params (string Key, string Value)[] values) =>
        new(values.Select(item => new KeyValuePair<string, string>(item.Key, item.Value)));
}
