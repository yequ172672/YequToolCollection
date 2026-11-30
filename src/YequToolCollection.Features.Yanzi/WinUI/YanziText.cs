using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using YequToolCollection.Features.Yanzi.Menus;
using YequToolCollection.UI;

namespace YequToolCollection.Features.Yanzi.WinUI;

internal sealed class YanziText
{
    private readonly Presentation presentation = new(Path.Combine(AppContext.BaseDirectory, "YequToolCollection.UIHost.pri"));

    private readonly string preferencesPath;
    private readonly DispatcherQueueTimer refreshTimer;
    private FrameworkElement? hostRoot;
    private DateTime? lastWrite;
    private int attachedSurfaces;

    internal YanziText(string profile)
    {
        preferencesPath = Path.Combine(profile, "host.json");
        refreshTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        refreshTimer.Interval = TimeSpan.FromMilliseconds(350);
        refreshTimer.Tick += (_, _) => RefreshPreferences();
        RefreshPreferences();
    }

    internal void RefreshPreferences()
    {
        if (hostRoot is not null)
            return;

        try
        {
            // General settings can change language before the Yanzi page is ever
            // opened. UIHost commits the selection with an atomic host.json move.
            var writeTime = File.GetLastWriteTimeUtc(preferencesPath);
            if (writeTime == lastWrite)
                return;
            string? language = null;
            if (File.Exists(preferencesPath))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(preferencesPath));
                if (document.RootElement.TryGetProperty("Language", out var value) &&
                    value.ValueKind == JsonValueKind.String)
                    language = value.GetString();
            }
            lastWrite = writeTime;
            Apply(language);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning(error.Message);
        }
    }

    internal void FollowHost(Window owner)
    {
        if (owner.Content is not FrameworkElement root || ReferenceEquals(hostRoot, root))
            return;
        hostRoot = root;
        refreshTimer.Stop();

        void Refresh()
        {
            // WindowManager stamps the selected language on the root, including when
            // the Yanzi page is cached while General settings is displayed.
            if (root.Language is "en-US" or "zh-CN" or "zh-TW")
                Apply(Presentation.ResolveLanguage(root.Language));
        }

        var callback = root.RegisterPropertyChangedCallback(FrameworkElement.LanguageProperty, (_, _) => Refresh());
        owner.Closed += (_, _) =>
        {
            root.UnregisterPropertyChangedCallback(FrameworkElement.LanguageProperty, callback);
            if (!ReferenceEquals(hostRoot, root))
                return;
            hostRoot = null;
            if (attachedSurfaces > 0)
                refreshTimer.Start();
        };
        Refresh();
    }

    private void Apply(string? language) => presentation.Apply(ThemeMode.System, language);

    internal string this[string key] => presentation.Text(key);
    internal string Text(string key, params object[] arguments) =>
        string.Format(this["Yanzi_" + key], arguments);

    internal string RadialName(RadialPage page) => page.Name == "Radial menu" ? Text("Radial") : page.Name;
    internal string GroupName(QuickPanelGroup group) => group.Name == "Quick panel" ? Text("Panel") : group.Name;
    internal string FolderName(QuickPanelSlot folder) =>
        folder.FolderName is null or "Folder" ? Text("Folder") : folder.FolderName;

    internal void Attach(FrameworkElement root, Action refresh)
    {
        void ApplyLanguage()
        {
            root.Language = Presentation.LanguageTag(presentation.Language);
            refresh();
        }

        root.Loaded += (_, _) =>
        {
            presentation.LanguageChanged += ApplyLanguage;
            if (++attachedSurfaces == 1 && hostRoot is null)
                refreshTimer.Start();
            ApplyLanguage();
        };
        root.Unloaded += (_, _) =>
        {
            presentation.LanguageChanged -= ApplyLanguage;
            if (--attachedSurfaces == 0)
                refreshTimer.Stop();
        };
        ApplyLanguage();
    }
}
