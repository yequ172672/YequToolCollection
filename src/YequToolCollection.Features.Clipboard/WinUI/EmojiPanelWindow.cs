using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using System.Net.Http;
using WinRT.Interop;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using YequToolCollection.UI;

namespace YequToolCollection.Features.Clipboard.WinUI;

internal sealed class EmojiPanelWindow : Window
{
    private readonly Presentation presentation;
    private readonly EmojiFavoritesStore favorites;
    private readonly Grid root = new() { Padding = new Thickness(12), RowSpacing = 8 };
    private readonly Pivot tabs = new();
    private readonly PivotItem emoji = new(), images = new();
    private readonly Button add = new(), remove = new(), paste = new(), close = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly GridView files = new() { SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true, AllowDrop = true };
    private readonly ComboBox categories = new();
    private static readonly (string English, string Chinese, string Traditional, string Glyphs)[] Categories =
    [
        ("Smileys", "笑脸", "笑臉", "😀 😃 😄 😁 😆 😅 😂 🤣 🙂 🙃 🫠 😉 😊 😇 🥰 😍 🤩 😘 😗 ☺️ 😚 😙 🥲 😋 😛 😜 🤪 😝 🤑 🤗 🤭 🫢 🤫 🤔 🤐 🤨 😐 😑 😶 😏 😒 🙄 😬 😮 😴 😷 🤒 🤕 🤢 🥵 🥶 🥴 😵 🤯 🤠 🥳 😎 🤓 🧐 😕 😟 🙁 ☹️ 😯 😳 🥺 😢 😭 😱 😖 😣 😞 😓 😩 😫 😤 😡 😠 🤬 😈 💀 👻 👽 🤖"),
        ("People and gestures", "人物与手势", "人物與手勢", "👋 🤚 🖐️ ✋ 🖖 🫱 🫲 👌 🤌 🤏 ✌️ 🤞 🤟 🤘 🤙 👈 👉 👆 👇 ☝️ 👍 👎 ✊ 👊 🤛 🤜 👏 🙌 🫶 👐 🤲 🤝 🙏 ✍️ 💪 👀 🧠 👶 🧒 👩 👨 🧑 👴 👵 🙋 🙆 🙅 🤷 🤦 🧑‍💻 🧑‍🔧 🧑‍🍳 🧑‍🎨 🧑‍🚀 💃 🕺 🚶 🏃"),
        ("Animals and nature", "动物与自然", "動物與自然", "🐶 🐱 🐭 🐹 🐰 🦊 🐻 🐼 🐨 🐯 🦁 🐮 🐷 🐸 🐵 🐔 🐧 🐦 🐤 🦆 🦉 🦋 🐝 🐞 🐢 🐍 🦎 🐙 🦑 🦀 🐠 🐬 🐳 🦈 🐈 🐕 🦌 🐘 🦒 🐾 🌱 🌿 🍀 🌵 🌲 🌳 🌴 🌷 🌸 🌹 🌻 🍂 🍃 ☀️ 🌙 ⭐ 🌈 ☁️ 🌧️ ❄️ 🔥 🌊"),
        ("Food and drink", "美食饮品", "美食飲品", "🍏 🍎 🍐 🍊 🍋 🍌 🍉 🍇 🍓 🫐 🍒 🍑 🥭 🍍 🥥 🥝 🍅 🥑 🍆 🥔 🥕 🌽 🌶️ 🥒 🥬 🥦 🍄 🥐 🍞 🧀 🥚 🍳 🥓 🍔 🍟 🍕 🌭 🥪 🌮 🍜 🍣 🍱 🍙 🍚 🍛 🥟 🍦 🍩 🍪 🎂 🍰 🍫 🍬 🍵 ☕ 🧋 🍺 🍷 🥂"),
        ("Travel and places", "旅行与地点", "旅行與地點", "🚗 🚕 🚌 🚎 🏎️ 🚓 🚑 🚒 🚚 🚲 🛴 🏍️ 🚂 🚆 🚇 🚝 ✈️ 🚁 🚀 🛸 🚢 ⛵ ⚓ 🚦 🗺️ 🧭 🏔️ ⛺ 🏖️ 🏜️ 🏕️ 🗻 🏠 🏢 🏫 🏥 🏰 🗼 🗽 🌆 🌃 🎡 🎢"),
        ("Activities and objects", "活动与物品", "活動與物品", "⚽ 🏀 🏈 ⚾ 🎾 🏐 🎱 🏓 🏸 🥊 🛹 🏂 🏄 🏆 🏅 🎯 🎮 🎲 🎸 🎹 🥁 🎤 🎧 🎬 🎨 🎭 📷 📱 💻 ⌨️ 💾 💡 🔦 📚 📖 📝 ✏️ 📌 🔖 📎 📅 📁 🔒 🔑 🔧 🧰 🧪 🔬 🎁 🎈 🎉 🎊"),
        ("Symbols", "符号", "符號", "❤️ 🧡 💛 💚 💙 💜 🖤 🤍 🤎 💔 ❤️‍🔥 ✨ 💫 💯 💬 💭 🔔 🎵 ✅ ❎ ❌ ⚠️ 🚫 ❓ ❗ ℹ️ 🆗 🆕 🆙 🔗 ➕ ➖ ♻️ ➡️ ⬅️ ⬆️ ⬇️ ▶️ ⏸️ ⏹️ 🔁 🔀 ♾️ ™️ ©️ ®️"),
        ("Flags", "旗帜", "旗幟", "🏁 🚩 🏳️ 🏴 🏳️‍🌈 🏳️‍⚧️ 🇨🇳 🇹🇼 🇭🇰 🇯🇵 🇰🇷 🇸🇬 🇮🇳 🇦🇺 🇳🇿 🇺🇸 🇨🇦 🇲🇽 🇧🇷 🇬🇧 🇫🇷 🇩🇪 🇮🇹 🇪🇸 🇵🇹 🇳🇱 🇸🇪 🇳🇴 🇫🇮 🇩🇰 🇨🇭 🇵🇱 🇺🇦 🇿🇦 🇪🇺"),
    ];
    private readonly Func<ClipboardSnapshot, Task> send;
    private readonly Win32PastePayloadResolver resolver;
    private bool busy, closed;
    private static readonly HttpClient DropHttp = new();
    private readonly CancellationTokenSource lifetime = new();

    internal EmojiPanelWindow(Presentation presentation, TierStorage profile, Func<ClipboardSnapshot, Task> send,
        string? initialTab, Func<string, string, Task> saveOption)
    {
        this.presentation = presentation;
        this.send = send;
        favorites = profile.EmojiFavorites;
        resolver = new(profile.Attachments);
        root.RowDefinitions.Add(new());
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var glyphs = new GridView
        {
            IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None,
            FontFamily = new FontFamily("Segoe UI Emoji"), FontSize = 23
        };
        glyphs.ItemClick += async (_, args) => await RunAsync(() => SendAsync(new(0, Text: (string)args.ClickedItem)));
        var picker = new Grid { RowSpacing = 6 };
        picker.RowDefinitions.Add(new() { Height = GridLength.Auto });
        picker.RowDefinitions.Add(new());
        picker.Children.Add(categories);
        categories.SelectionChanged += (_, _) =>
        {
            if (categories.SelectedIndex >= 0) glyphs.ItemsSource = Categories[categories.SelectedIndex].Glyphs.Split(' ');
        };
        Grid.SetRow(glyphs, 1);
        picker.Children.Add(glyphs);
        emoji.Content = picker;
        images.Content = files;
        files.SelectionChanged += (_, _) => UpdateActions();
        tabs.SelectionChanged += (_, _) => UpdateActions();
        async Task SendFavoriteAsync(Favorite item)
        {
            await SendAsync(await resolver.ResolveAsync(new ClipboardEntry
            {
                ContentType = ClipboardContentType.Image, Content = item.Path
            }, false, CancellationToken.None));
        }
        paste.Click += async (_, _) => { if (files.SelectedItem is Favorite item) await RunAsync(() => SendFavoriteAsync(item)); };
        files.ItemClick += async (_, args) => await RunAsync(() => SendFavoriteAsync((Favorite)args.ClickedItem));
        files.ContainerContentChanging += (_, args) =>
        {
            if (args.InRecycleQueue || args.Item is not Favorite item) return;
            var image = new Image { Width = 84, Height = 76, Stretch = Stretch.Uniform };
            image.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 128, UriSource = new Uri(item.Path) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(image, item.ToString());
            ToolTipService.SetToolTip(image, item.ToString());
            image.RightTapped += async (_, e) =>
            {
                e.Handled = true;
                await RunAsync(async () => { await Task.Run(() => favorites.Remove(item.Path)); await RefreshAsync(); });
            };
            args.ItemContainer.Content = image;
            args.Handled = true;
        };
        root.AllowDrop = true;
        root.DragOver += (_, args) =>
        {
            var view = args.DataView;
            if (!busy && (view.Contains(StandardDataFormats.StorageItems) || view.Contains(StandardDataFormats.Bitmap) ||
                view.Contains(StandardDataFormats.WebLink) || view.Contains(StandardDataFormats.Text)))
                args.AcceptedOperation = DataPackageOperation.Copy;
            args.Handled = true;
        };
        root.Drop += async (_, args) =>
        {
            args.Handled = true;
            var deferral = args.GetDeferral();
            try { await RunAsync(() => ImportDropAsync(args.DataView)); }
            finally { deferral.Complete(); }
        };
        tabs.Items.Add(emoji);
        tabs.Items.Add(images);
        tabs.SelectedItem = initialTab == "favorites" ? images : emoji;
        tabs.SelectionChanged += async (sender, args) =>
        {
            if (ReferenceEquals(args.OriginalSource, tabs) && !closed)
            {
                try { await saveOption("app.emoji_panel_tab", ReferenceEquals(tabs.SelectedItem, images) ? "favorites" : "emoji"); }
                catch (Exception error) { System.Diagnostics.Trace.TraceWarning(error.Message); }
            }
        };
        root.Children.Add(tabs);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var button in new[] { add, remove, paste, close }) actions.Children.Add(button);
        Grid.SetRow(actions, 1);
        root.Children.Add(actions);
        Grid.SetRow(status, 2);
        root.Children.Add(status);
        add.Click += async (_, _) => await RunAsync(ImportAsync);
        remove.Click += async (_, _) => await RunAsync(async () =>
        {
            if (files.SelectedItem is not Favorite item) return;
            var confirm = new ContentDialog { XamlRoot = root.XamlRoot, Title = Text("RemoveEmojiImage"), Content = item.ToString(),
                PrimaryButtonText = Text("Delete"), CloseButtonText = Text("Cancel"), DefaultButton = ContentDialogButton.Close };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary || closed) return;
            await Task.Run(() => favorites.Remove(item.Path));
            await RefreshAsync();
        });
        close.Click += (_, _) => Close();
        Content = root;
        WindowChrome.UsePanel(this, root);
        AppWindow.Resize(WindowChrome.ToPhysicalSize(this, 510, 400));
        presentation.LanguageChanged += RefreshPresentation;
        presentation.ThemeChanged += RefreshPresentation;
        Closed += (_, _) =>
        {
            closed = true;
            lifetime.Cancel();
            lifetime.Dispose();
            presentation.LanguageChanged -= RefreshPresentation;
            presentation.ThemeChanged -= RefreshPresentation;
        };
        RefreshPresentation();
        UpdateActions();
    }

    internal Task LoadAsync() => RunAsync(RefreshAsync);

    private async Task ImportAsync()
    {
        var picker = new FileOpenPicker();
        foreach (string extension in new[] { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".avif" })
            picker.FileTypeFilter.Add(extension);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var selection = await picker.PickMultipleFilesAsync();
        if (closed || selection.Count == 0) return;
        await ImportFilesAsync(selection.Select(file => file.Path));
    }

    private async Task ImportFilesAsync(IEnumerable<string> paths)
    {
        var token = lifetime.Token;
        bool failed = await Task.Run(() =>
        {
            bool skipped = false;
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                try { favorites.SaveFile(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { skipped = true; }
            }
            return skipped;
        }, token);
        await RefreshAsync();
        if (closed) return;
        tabs.SelectedItem = images;
        if (failed) status.Text = Text("EmojiImportError");
    }

    private async Task ImportDropAsync(DataPackageView view)
    {
        var token = lifetime.Token;
        if (view.Contains(StandardDataFormats.StorageItems))
        {
            var items = await view.GetStorageItemsAsync();
            if (!closed) await ImportFilesAsync(items.OfType<global::Windows.Storage.StorageFile>().Select(file => file.Path));
            return;
        }
        string? value = view.Contains(StandardDataFormats.WebLink) ? (await view.GetWebLinkAsync()).AbsoluteUri :
            view.Contains(StandardDataFormats.Text) ? (await view.GetTextAsync()).Trim() : null;
        if (value?.StartsWith("data:image/", StringComparison.Ordinal) == true)
            await Task.Run(() => favorites.SaveDataUrl(value), token);
        else if (view.Contains(StandardDataFormats.Bitmap))
        {
            using var stream = await (await view.GetBitmapAsync()).OpenReadAsync();
            if (stream.Size > ClipboardImages.MaximumBytes) throw new InvalidDataException(Text("EmojiImportError"));
            var decoder = await global::Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
            if ((long)decoder.PixelWidth * decoder.PixelHeight > 16_000_000) throw new InvalidDataException(Text("EmojiImportError"));
            using var pixels = await decoder.GetSoftwareBitmapAsync();
            using var png = new global::Windows.Storage.Streams.InMemoryRandomAccessStream();
            var encoder = await global::Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(global::Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, png);
            encoder.SetSoftwareBitmap(pixels);
            await encoder.FlushAsync();
            if (png.Size > ClipboardImages.MaximumBytes) throw new InvalidDataException(Text("EmojiImportError"));
            png.Seek(0);
            using var input = png.AsStreamForRead();
            using var bytes = new MemoryStream();
            await input.CopyToAsync(bytes, token);
            await Task.Run(() => favorites.SaveDataUrl("data:image/png;base64," + Convert.ToBase64String(bytes.ToArray())), token);
        }
        else if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            using var response = await DropHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentType?.MediaType is not { } mime || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(Text("EmojiImportError"));
            var bytes = await HttpPayload.ReadAsync(response.Content, ClipboardImages.MaximumBytes, deadline.Token);
            await Task.Run(() => favorites.SaveDataUrl($"data:{mime};base64,{Convert.ToBase64String(bytes)}"), token);
        }
        else return;
        if (closed) return;
        tabs.SelectedItem = images;
        await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        var items = await Task.Run(favorites.List);
        if (!closed) files.ItemsSource = items.Select(path => new Favorite(path)).ToArray();
    }

    private async Task SendAsync(ClipboardSnapshot payload)
    {
        if (closed) return;
        await send(payload);
        if (!closed) Close();
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (busy || closed) return;
        busy = true;
        UpdateActions();
        status.Text = "";
        try { await action(); }
        catch (Exception error) { System.Diagnostics.Trace.TraceError(error.ToString()); if (!closed) status.Text = Text("ActionError"); }
        finally
        {
            busy = false;
            if (!closed) UpdateActions();
        }
    }

    private void UpdateActions()
    {
        bool imagesActive = ReferenceEquals(tabs.SelectedItem, images);
        add.Visibility = remove.Visibility = paste.Visibility = imagesActive ? Visibility.Visible : Visibility.Collapsed;
        add.IsEnabled = !busy;
        remove.IsEnabled = paste.IsEnabled = !busy && files.SelectedItem is Favorite;
    }

    private void RefreshPresentation()
    {
        presentation.ApplyTo(root);
        Title = Text("EmojiPanel");
        int category = Math.Max(0, categories.SelectedIndex);
        categories.ItemsSource = Categories.Select(value => presentation.Language switch
        {
            "zh" => value.Chinese, "tw" => value.Traditional, _ => value.English
        }).ToArray();
        categories.SelectedIndex = category;
        emoji.Header = Title;
        images.Header = Text("EmojiFavorites");
        add.Content = Text("ImportEmojiImages");
        remove.Content = Text("RemoveEmojiImage");
        paste.Content = Text("Paste");
        close.Content = Text("Close");
    }

    private string Text(string key) => presentation.Text(key);
    private sealed record Favorite(string Path)
    {
        public override string ToString() => System.IO.Path.GetFileName(Path);
    }
}
