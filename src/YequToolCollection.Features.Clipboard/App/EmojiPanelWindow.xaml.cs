using System.IO;
using System.Net.Http;
using System.Text;
using System.Windows.Media.Imaging;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using YequToolCollection.Features.Clipboard.Infrastructure;
using YequToolCollection.Features.Clipboard.Core;
using FileDialog = Microsoft.Win32.OpenFileDialog;

namespace YequToolCollection.Features.Clipboard.App;

public partial class EmojiPanelWindow : Window
{
    private static readonly HttpClient DropHttp = new();
    private readonly EmojiFavoritesStore store;
    private readonly PreviewMedia media;
    private readonly CancellationTokenSource lifetime = new();
    private bool busy;
    internal string? Selection { get; private set; }
    internal bool IsImage { get; private set; }
    internal string ActiveTab => Tabs.SelectedItem == FavoritesTab ? "favorites" : "emoji";

    internal EmojiPanelWindow(EmojiFavoritesStore store, PreviewMedia media, string? initialTab)
    {
        this.store = store;
        this.media = media;
        InitializeComponent();
        Title = Presentation.Text("EmojiPanel", "Emoji");
        EmojiTab.Header = Presentation.Text("Emoji", "Emoji");
        FavoritesTab.Header = Presentation.Text("EmojiFavorites", "Favorites");
        Import.Content = Presentation.Text("ImportEmojiImages", "Add images…");
        Categories.ItemsSource = new EmojiCategory[]
        {
            new(Presentation.Text("EmojiSmileys", "Smileys"), "😀 😃 😄 😁 😆 😅 😂 🤣 🙂 🙃 🫠 😉 😊 😇 🥰 😍 🤩 😘 😗 ☺️ 😚 😙 🥲 😋 😛 😜 🤪 😝 🤑 🤗 🤭 🫢 🤫 🤔 🤐 🤨 😐 😑 😶 😏 😒 🙄 😬 😮 😴 😷 🤒 🤕 🤢 🥵 🥶 🥴 😵 🤯 🤠 🥳 😎 🤓 🧐 😕 😟 🙁 ☹️ 😯 😳 🥺 😢 😭 😱 😖 😣 😞 😓 😩 😫 😤 😡 😠 🤬 😈 💀 👻 👽 🤖"),
            new(Presentation.Text("EmojiPeople", "People and gestures"), "👋 🤚 🖐️ ✋ 🖖 🫱 🫲 👌 🤌 🤏 ✌️ 🤞 🤟 🤘 🤙 👈 👉 👆 👇 ☝️ 👍 👎 ✊ 👊 🤛 🤜 👏 🙌 🫶 👐 🤲 🤝 🙏 ✍️ 💪 👀 🧠 👶 🧒 👩 👨 🧑 👴 👵 🙋 🙆 🙅 🤷 🤦 🧑‍💻 🧑‍🔧 🧑‍🍳 🧑‍🎨 🧑‍🚀 💃 🕺 🚶 🏃"),
            new(Presentation.Text("EmojiNature", "Animals and nature"), "🐶 🐱 🐭 🐹 🐰 🦊 🐻 🐼 🐨 🐯 🦁 🐮 🐷 🐸 🐵 🐔 🐧 🐦 🐤 🦆 🦉 🦋 🐝 🐞 🐢 🐍 🦎 🐙 🦑 🦀 🐠 🐬 🐳 🦈 🐈 🐕 🦌 🐘 🦒 🐾 🌱 🌿 🍀 🌵 🌲 🌳 🌴 🌷 🌸 🌹 🌻 🍂 🍃 ☀️ 🌙 ⭐ 🌈 ☁️ 🌧️ ❄️ 🔥 🌊"),
            new(Presentation.Text("EmojiFood", "Food and drink"), "🍏 🍎 🍐 🍊 🍋 🍌 🍉 🍇 🍓 🫐 🍒 🍑 🥭 🍍 🥥 🥝 🍅 🥑 🍆 🥔 🥕 🌽 🌶️ 🥒 🥬 🥦 🍄 🥐 🍞 🧀 🥚 🍳 🥓 🍔 🍟 🍕 🌭 🥪 🌮 🍜 🍣 🍱 🍙 🍚 🍛 🥟 🍦 🍩 🍪 🎂 🍰 🍫 🍬 🍵 ☕ 🧋 🍺 🍷 🥂"),
            new(Presentation.Text("EmojiTravel", "Travel and places"), "🚗 🚕 🚌 🚎 🏎️ 🚓 🚑 🚒 🚚 🚲 🛴 🏍️ 🚂 🚆 🚇 🚝 ✈️ 🚁 🚀 🛸 🚢 ⛵ ⚓ 🚦 🗺️ 🧭 🏔️ ⛺ 🏖️ 🏜️ 🏕️ 🗻 🏠 🏢 🏫 🏥 🏰 🗼 🗽 🌆 🌃 🎡 🎢"),
            new(Presentation.Text("EmojiActivities", "Activities and objects"), "⚽ 🏀 🏈 ⚾ 🎾 🏐 🎱 🏓 🏸 🥊 🛹 🏂 🏄 🏆 🏅 🎯 🎮 🎲 🎸 🎹 🥁 🎤 🎧 🎬 🎨 🎭 📷 📱 💻 ⌨️ 💾 💡 🔦 📚 📖 📝 ✏️ 📌 🔖 📎 📅 📁 🔒 🔑 🔧 🧰 🧪 🔬 🎁 🎈 🎉 🎊"),
            new(Presentation.Text("EmojiSymbols", "Symbols"), "❤️ 🧡 💛 💚 💙 💜 🖤 🤍 🤎 💔 ❤️‍🔥 ✨ 💫 💯 💬 💭 🔔 🎵 ✅ ❎ ❌ ⚠️ 🚫 ❓ ❗ ℹ️ 🆗 🆕 🆙 🔗 ➕ ➖ ♻️ ➡️ ⬅️ ⬆️ ⬇️ ▶️ ⏸️ ⏹️ 🔁 🔀 ♾️ ™️ ©️ ®️"),
            new(Presentation.Text("EmojiFlags", "Flags"), "🏁 🚩 🏳️ 🏴 🏳️‍🌈 🏳️‍⚧️ 🇨🇳 🇹🇼 🇭🇰 🇯🇵 🇰🇷 🇸🇬 🇮🇳 🇦🇺 🇳🇿 🇺🇸 🇨🇦 🇲🇽 🇧🇷 🇬🇧 🇫🇷 🇩🇪 🇮🇹 🇪🇸 🇵🇹 🇳🇱 🇸🇪 🇳🇴 🇫🇮 🇩🇰 🇨🇭 🇵🇱 🇺🇦 🇿🇦 🇪🇺")
        };
        Categories.SelectedIndex = 0;
        Tabs.SelectedItem = initialTab == "favorites" ? FavoritesTab : EmojiTab;
        FavoriteSelected(Favorites, null!);
        Loaded += async (_, _) => await UpdateAsync(RefreshAsync);
        Closed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
    }

    private sealed record EmojiCategory(string Label, string Glyphs)
    {
        public override string ToString() => Label;
    }
    private sealed record FavoriteRow(string Path, string Name, ImageSource? Thumbnail);

    private void ChooseCategory(object sender, SelectionChangedEventArgs e)
    {
        if (Categories.SelectedItem is not EmojiCategory data)
            return;
        Glyphs.Children.Clear();
        EmojiScroll.ScrollToTop();
        foreach (string glyph in data.Glyphs.Split(' '))
        {
            var button = new System.Windows.Controls.Button
            {
                Content = glyph, FontSize = 21, FontFamily = new("Segoe UI Emoji"),
                Width = 42, Height = 42, Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(0)
            };
            button.Click += (_, _) => Choose(glyph, image: false);
            Glyphs.Children.Add(button);
        }
    }

    private void Choose(string value, bool image)
    {
        Selection = value;
        IsImage = image;
        DialogResult = true;
    }

    private void FavoriteSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Send is not null)
            Send.IsEnabled = Remove.IsEnabled = !busy && Favorites.SelectedItem is FavoriteRow;
    }

    private void FavoriteActivated(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(Favorites, source) is ListBoxItem)
            SendClick(sender, e);
    }

    private void FavoriteOneClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || busy ||
            e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(Favorites, source) is not ListBoxItem item) return;
        Favorites.SelectedItem = item.DataContext;
        if (Favorites.SelectedItem is FavoriteRow favorite)
            Choose(favorite.Path, image: true);
    }

    private async void FavoriteQuickRemove(object sender, MouseButtonEventArgs e)
    {
        if (busy || e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(Favorites, source) is not ListBoxItem item ||
            item.DataContext is not FavoriteRow favorite) return;
        e.Handled = true;
        await UpdateAsync(async () =>
        {
            await Task.Run(() => store.Remove(favorite.Path), lifetime.Token);
            await RefreshAsync();
        });
    }

    private void SendClick(object sender, RoutedEventArgs e)
    {
        if (!busy && Favorites.SelectedItem is FavoriteRow favorite)
            Choose(favorite.Path, image: true);
    }

    private async void ImportClick(object sender, RoutedEventArgs e)
    {
        var dialog = new FileDialog { Multiselect = true, CheckFileExists = true,
            Filter = $"{Presentation.Text("Image")}|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.avif" };
        if (dialog.ShowDialog(this) == true)
            await ImportAsync(dialog.FileNames);
    }

    private void FavoriteDragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = !busy && (e.AllowedEffects & DragDropEffects.Copy) != 0 &&
            (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop) ||
                e.Data.GetDataPresent(System.Windows.DataFormats.Bitmap) || GetImageLink(e.Data) is not null)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void FavoriteDrop(object sender, System.Windows.DragEventArgs e)
    {
        e.Handled = true;
        if (busy || (e.AllowedEffects & DragDropEffects.Copy) == 0)
            return;
        try
        {
            if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] { Length: > 0 } paths)
            {
                Tabs.SelectedItem = FavoritesTab;
                await ImportAsync(paths);
            }
            else if (GetImageLink(e.Data) is { } dataUrl && dataUrl.StartsWith("data:image/", StringComparison.Ordinal))
            {
                Tabs.SelectedItem = FavoritesTab;
                await UpdateAsync(async () =>
                {
                    await Task.Run(() => store.SaveDataUrl(dataUrl), lifetime.Token);
                    await RefreshAsync();
                });
            }
            else if (e.Data.GetData(System.Windows.DataFormats.Bitmap) is BitmapSource bitmap)
            {
                Tabs.SelectedItem = FavoritesTab;
                await ImportBitmapAsync(bitmap);
            }
            else if (GetImageLink(e.Data) is { } link && Uri.TryCreate(link, UriKind.Absolute, out var uri))
            {
                Tabs.SelectedItem = FavoritesTab;
                await ImportDroppedUrlAsync(uri);
            }
            else
                e.Effects = DragDropEffects.None;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or ArgumentException or IOException)
        {
            e.Effects = DragDropEffects.None;
            Notice.Text = Presentation.Text("EmojiImportError");
        }
    }

    private Task ImportBitmapAsync(BitmapSource bitmap) => UpdateAsync(async () =>
    {
        if ((long)bitmap.PixelWidth * bitmap.PixelHeight > 16_000_000)
            throw new InvalidDataException("Dropped image is too large.");
        var snapshot = bitmap.IsFrozen ? bitmap : bitmap.Clone();
        snapshot.Freeze();
        await Task.Run(() =>
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(snapshot));
            using var bytes = new MemoryStream();
            encoder.Save(bytes);
            if (bytes.Length > ClipboardImages.MaximumBytes)
                throw new InvalidDataException("Dropped image is too large.");
            store.SaveDataUrl("data:image/png;base64," + Convert.ToBase64String(bytes.ToArray()));
        }, lifetime.Token);
        await RefreshAsync();
    });

    private Task ImportDroppedUrlAsync(Uri uri) => UpdateAsync(async () =>
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        using var response = await DropHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        string? mime = response.Content.Headers.ContentType?.MediaType;
        if (mime is null || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
            response.Content.Headers.ContentLength is > ClipboardImages.MaximumBytes)
            throw new InvalidDataException("Dropped URL is not a supported image.");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(buffer, token)) != 0)
        {
            if (output.Length + read > ClipboardImages.MaximumBytes)
                throw new InvalidDataException("Dropped image is too large.");
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
        string dataUrl = $"data:{mime};base64,{Convert.ToBase64String(output.ToArray())}";
        await Task.Run(() => store.SaveDataUrl(dataUrl), lifetime.Token);
        await RefreshAsync();
    });

    private static string? GetImageLink(System.Windows.IDataObject data)
    {
        foreach (var format in new[] { "UniformResourceLocatorW", "UniformResourceLocator", System.Windows.DataFormats.UnicodeText })
        {
            if (!data.GetDataPresent(format))
                continue;
            string? value = data.GetData(format) switch
            {
                string text => text,
                MemoryStream stream when stream.Length <= 8192 =>
                    (format.EndsWith('W') ? Encoding.Unicode : Encoding.UTF8).GetString(stream.ToArray()),
                _ => null
            };
            value = value?.TrimEnd('\0').Trim();
            if (value is null)
                continue;
            if (value.StartsWith("data:image/", StringComparison.Ordinal))
                return value;
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0)
                return uri.AbsoluteUri;
        }
        return null;
    }

    private Task ImportAsync(string[] paths) => UpdateAsync(async () =>
    {
        var token = lifetime.Token;
        int failures = await Task.Run(() =>
        {
            int failed = 0;
            foreach (string path in paths)
            {
                token.ThrowIfCancellationRequested();
                try { store.SaveFile(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    failed++;
                }
            }
            return failed;
        }, token);
        await RefreshAsync();
        if (failures > 0)
            Notice.Text = Presentation.Text("EmojiImportError", "Some images could not be added.");
    });

    private async void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (Favorites.SelectedItem is not FavoriteRow favorite ||
            System.Windows.MessageBox.Show(this, Presentation.Text("RemoveEmojiFavorite", "Remove this image from favorites?"),
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await UpdateAsync(async () =>
        {
            await Task.Run(() => store.Remove(favorite.Path), lifetime.Token);
            await RefreshAsync();
        });
    }

    private async Task RefreshAsync()
    {
        var token = lifetime.Token;
        var paths = await Task.Run(store.List, token);
        var rows = paths.Select(path => new FavoriteRow(path, Path.GetFileName(path), null)).ToArray();
        Favorites.ItemsSource = rows;
        Favorites.SelectedIndex = rows.Length == 0 ? -1 : 0;
        if (rows.Length == 0)
            return;

        // Defer thumbnails to the dispatcher after the names and controls are available.
        _ = LoadThumbnailsAsync(rows, token);
    }

    private async Task LoadThumbnailsAsync(FavoriteRow[] rows, CancellationToken token)
    {
        try
        {
            var hydrated = new System.Collections.ObjectModel.ObservableCollection<FavoriteRow>(rows);
            Favorites.ItemsSource = hydrated;
            Favorites.SelectedIndex = 0;
            for (int i = 0; i < rows.Length; i++)
            {
                var image = await media.ImageAsync(rows[i].Path, 96, token);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(Favorites.ItemsSource, hydrated))
                    return;
                var selection = Favorites.SelectedIndex;
                hydrated[i] = rows[i] with { Thumbnail = image };
                if (selection == i)
                    Favorites.SelectedIndex = i;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { System.Diagnostics.Trace.TraceError("Favorite preview failed: {0}", error.GetType().Name); }
    }

    private async Task UpdateAsync(Func<Task> operation)
    {
        if (busy)
            return;
        busy = true;
        Import.IsEnabled = false;
        FavoriteSelected(Favorites, null!);
        Notice.Text = "";
        try { await operation(); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError("Emoji favorites failed: {0}", error.GetType().Name);
            Notice.Text = Presentation.Text("ActionError");
        }
        finally
        {
            busy = false;
            Import.IsEnabled = true;
            FavoriteSelected(Favorites, null!);
        }
    }
}
