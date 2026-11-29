using System.Windows;
using System.Windows.Media;
using Xunit;
using YequToolCollection.UI;
using ThemeMode = YequToolCollection.Contracts.ThemeMode;

namespace YequToolCollection.Tests;

public class PresentationTests
{
    [Theory]
    [InlineData("zh-Hant-HK", "tw")]
    [InlineData("zh-TW", "tw")]
    [InlineData("zh-CN", "zh")]
    [InlineData("en-US", "en")]
    public void ResolvesSystemLanguage(string culture, string expected) =>
        Assert.Equal(expected, ThemeAndLocalizationService.ResolveLanguage(culture));

    [Fact]
    public async Task SwapsActualResourcesAndPreservesUnrelatedDictionaryPrecedence()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new Application();
                var label = new System.Windows.Controls.TextBlock();
                var root = label.Resources;
                var system = (HighContrast: false, Dark: true);
                using (var service = new ThemeAndLocalizationService(root, () => system))
                {
                    var other = new ResourceDictionary { ["Other"] = "other" };
                    root.MergedDictionaries.Insert(0, other);
                    service.Apply(ThemeMode.System, "en");
                    label.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, "Settings");
                    Assert.Equal("Settings", label.Text);
                    Assert.Equal("Check for updates", service.Text("HostUpdateCheck"));
                    Assert.True(service.IsDark);
                    var dark = ((SolidColorBrush)root["Canvas"]).Color;
                    service.Apply(ThemeMode.Light, "zh");
                    Assert.False(service.IsDark);
                    Assert.NotEqual(dark, ((SolidColorBrush)root["Canvas"]).Color);
                    Assert.Equal("设置", service.Text("Settings"));
                    Assert.Equal("设置", label.Text);
                    Assert.Equal("检查更新", service.Text("HostUpdateCheck"));
                    system.HighContrast = true;
                    service.Apply(ThemeMode.Dark, "tw");
                    Assert.True(service.HighContrast);
                    Assert.Equal("設定", service.Text("Settings"));
                    Assert.Equal("檢查更新", service.Text("HostUpdateCheck"));
                    Assert.Equal("YequToolCollection", service.Text("ProductName"));
                    system.HighContrast = false;
                    service.Apply(ThemeMode.Dark, "en");
                    Assert.Equal(dark, ((SolidColorBrush)root["Canvas"]).Color);
                    Assert.Same(other, root.MergedDictionaries[0]);
                }
                Assert.Single(root.MergedDictionaries);
                app.Shutdown();
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
