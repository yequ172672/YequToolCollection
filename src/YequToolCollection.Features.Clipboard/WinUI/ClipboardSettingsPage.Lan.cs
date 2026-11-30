using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using WinRT.Interop;
using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Infrastructure;

namespace YequToolCollection.Features.Clipboard.WinUI;

public sealed partial class ClipboardSettingsPage
{
    private sealed record LanChatRow(LanMessage Item, string Label);

    private void AddLanActions(StackPanel panel, ClipboardTransfers transfers)
    {
        var pairing = Input("QrPayload");
        pairing.IsReadOnly = true;
        var qr = new Image { Width = 220, MaxHeight = 220, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        var peers = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var messages = new ListView { Header = presentation.Text("LanChat"), MaxHeight = 180, DisplayMemberPath = nameof(LanChatRow.Label) };
        var message = Input("LanMessage");
        foreach (var element in new UIElement[] { pairing, qr, peers, messages, message }) panel.Children.Add(element);
        LanTransferServer? previousServer = null;
        LanTransferClient? client = null;
        CancellationTokenSource? clientWork = null;
        var remoteMessages = new SortedDictionary<long, LanMessage>();
        IReadOnlyList<LanPeer> remotePeers = [];
        string deviceId = Guid.NewGuid().ToString("N"), deviceName = "", clientStatus = "LanDisabled";
        long lastMessage = -1;
        bool polling = false;
        Button join = null!, disconnect = null!, download = null!;
        join = ActionButton("JoinLan", JoinAsync);
        disconnect = ActionButton("LeaveLan", () => { Disconnect(); Refresh(); return Task.CompletedTask; });
        download = ActionButton("DownloadLanFile", async () =>
        {
            if (client is not { } remote || messages.SelectedItem is not LanChatRow { Item.MsgType: "file" } row) return;
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, owner);
            if (await picker.PickSingleFolderAsync() is not { } folder || client != remote) return;
            string destination = Path.Combine(folder.Path, Path.GetFileName(row.Item.FilePath) ?? "download");
            if (File.Exists(destination)) throw new SettingsApplyException("ChooseNewFile");
            await remote.DownloadAsync(row.Item.Content, destination, clientWork!.Token);
        });
        messages.SelectionChanged += (_, _) => UpdateDownload();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var button in new[] { join, disconnect, download }) actions.Children.Add(button);
        panel.Children.Add(actions);
        panel.Children.Add(ActionButton("OpenWebChat", () =>
        {
            HistoryWindow.OpenShell(RequireLan().Pairing.QrPayload.AbsoluteUri);
            return Task.CompletedTask;
        }));
        panel.Children.Add(ActionButton("SendMessage", async () =>
        {
            if (string.IsNullOrWhiteSpace(message.Text)) return;
            if (client != null) await client.SendTextAsync(message.Text, deviceId, deviceName, clientWork!.Token);
            else RequireLan().SendText(message.Text);
            message.Text = "";
            Refresh();
        }));
        panel.Children.Add(ActionButton("SendFiles", async () =>
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, owner);
            var files = await picker.PickMultipleFilesAsync();
            if (files.Count == 0) return;
            string[] paths = files.Select(file => file.Path).ToArray();
            if (client != null) await client.UploadAsync(paths, deviceId, deviceName, presentation.Text("SharedFiles"), clientWork!.Token);
            else RequireLan().ShareFiles(paths, presentation.Text("SharedFiles"));
            Refresh();
        }));
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += async (_, _) =>
        {
            Refresh();
            if (client is not { } remote || clientWork == null || polling) return;
            polling = true;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(clientWork.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var page = await remote.PollAsync(remoteMessages.Keys.LastOrDefault(), timeout.Token);
                if (remote == client)
                {
                    foreach (var item in page) Remember(item);
                    clientStatus = "LanJoined";
                }
            }
            catch (Exception error)
            {
                Trace.TraceWarning("LAN clipboard poll: {0}", error.GetType().Name);
                if (remote == client) clientStatus = "LanConnectionLost";
            }
            finally { polling = false; }
        };
        panel.Loaded += (_, _) => { Refresh(); timer.Start(); };
        panel.Unloaded += (_, _) => { timer.Stop(); Disconnect(); };
        disconnect.IsEnabled = download.IsEnabled = false;

        async Task RenderQrAsync(LanTransferServer server)
        {
            try
            {
                using var input = new MemoryStream(server.Pairing.CreateQrCode().Png);
                using var stream = input.AsRandomAccessStream();
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                if (server == transfers.LanServer) qr.Source = bitmap;
            }
            catch (Exception error) { Trace.TraceWarning("Clipboard QR image: {0}", error.GetType().Name); }
        }

        async Task JoinAsync()
        {
            var url = Input("QrPayload");
            var name = Input("LanDeviceName", Environment.MachineName);
            var editor = new StackPanel { Spacing = 4 };
            editor.Children.Add(url);
            editor.Children.Add(name);
            if (await AskAsync("JoinLan", editor, "JoinLan") != ContentDialogResult.Primary) return;
            if (!Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out var uri)) throw new SettingsApplyException("LanInvalidPairing");
            LanPairing link;
            try { link = LanPairing.Parse(uri); }
            catch (ArgumentException) { throw new SettingsApplyException("LanInvalidPairing"); }
            if (string.IsNullOrWhiteSpace(name.Text)) throw new SettingsApplyException("InvalidValue");
            Disconnect();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var remote = new LanTransferClient(link);
            try
            {
                var page = await remote.PollAsync(cancellationToken: timeout.Token);
                if (!panel.IsLoaded) { remote.Dispose(); return; }
                foreach (var item in page) Remember(item);
            }
            catch { remote.Dispose(); throw new SettingsApplyException("LanJoinFailed"); }
            clientWork = new();
            client = remote;
            deviceName = name.Text.Trim();
            clientStatus = "LanJoined";
            disconnect.IsEnabled = true;
            lastMessage = -1;
            Refresh();
            _ = WatchAsync(remote, clientWork.Token);
        }

        async Task WatchAsync(LanTransferClient remote, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await remote.WatchAsync(deviceId, deviceName,
                            list => _ = DispatcherQueue.TryEnqueue(() =>
                            {
                                if (client == remote)
                                    remotePeers = list;
                            }),
                            item => _ = DispatcherQueue.TryEnqueue(() =>
                            {
                                if (client == remote)
                                    Remember(item);
                            }), token);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested)
                    {
                        Trace.TraceWarning("LAN peer presence disconnected: {0}", error.GetType().Name);
                    }
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
                }
            }
            catch (Exception error) when (token.IsCancellationRequested &&
                error is OperationCanceledException or ObjectDisposedException or System.Net.WebSockets.WebSocketException or IOException) { }
        }

        void Disconnect()
        {
            var remote = client;
            client = null;
            clientWork?.Cancel();
            clientWork?.Dispose();
            clientWork = null;
            remote?.Dispose();
            remoteMessages.Clear();
            remotePeers = [];
            lastMessage = -1;
            join.IsEnabled = true;
            disconnect.IsEnabled = false;
        }

        void Remember(LanMessage item)
        {
            remoteMessages[item.Id] = item;
            while (remoteMessages.Count > 100)
                remoteMessages.Remove(remoteMessages.Keys.First());
        }

        LanTransferServer RequireLan() => transfers.LanServer ?? throw new SettingsApplyException("LanDisabled");
        void UpdateDownload() => download.IsEnabled = client is not null &&
            messages.SelectedItem is LanChatRow { Item: { MsgType: "file" } };
        void Refresh()
        {
            var server = transfers.LanServer;
            string payload = server?.Pairing.QrPayload.AbsoluteUri ?? "";
            if (pairing.Text != payload)
            {
                pairing.Text = payload;
                qr.Source = null;
                qr.Visibility = server is null ? Visibility.Collapsed : Visibility.Visible;
                if (server != null) _ = RenderQrAsync(server);
            }
            var connected = client is null ? server?.Peers ?? [] : remotePeers;
            string peerList = string.Format(presentation.Text("LanPeers"), connected.Count, string.Join(", ", connected.Select(peer => peer.Name)));
            peers.Text = client is null ? peerList : presentation.Text(clientStatus) + " · " + peerList;
            IEnumerable<LanMessage> list = client is null ? server?.History ?? [] : remoteMessages.Values;
            long latest = list.LastOrDefault()?.Id ?? 0;
            if (server == previousServer && latest == lastMessage)
                return;
            previousServer = server;
            lastMessage = latest;
            long? selected = (messages.SelectedItem as LanChatRow)?.Item.Id;
            var visible = list.TakeLast(100).Select(item => new LanChatRow(item,
                $"{item.SenderName} · {(item.MsgType == "text" ? item.Content : Path.GetFileName(item.FilePath) ?? presentation.Text("File"))}"))
                .ToArray();
            messages.ItemsSource = visible;
            messages.SelectedItem = visible.FirstOrDefault(row => row.Item.Id == selected);
            if (messages.SelectedItem is null && visible.Length > 0)
                messages.ScrollIntoView(visible[^1]);
            UpdateDownload();
        }
    }

}
