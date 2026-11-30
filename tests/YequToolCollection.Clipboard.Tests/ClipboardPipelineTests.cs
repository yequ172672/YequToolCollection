using System.Collections.Concurrent;
using System.Threading.Channels;
using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class ClipboardPipelineTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly PasteTarget Target = new(41, 42, 9000, @"C:\Program Files\Editor.exe");

    [Theory]
    [InlineData(null, null)]
    [InlineData("<html><body><img src=\"C:\\missing\\screenshot.png\"></body></html>", null)]
    [InlineData(null, @"C:\missing\screenshot.png")]
    public async Task SnowShot_copy_with_private_formats_saves_a_previewable_image(string? html, string? optionalFile)
    {
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jR0sAAAAASUVORK5CYII=";
        byte[] pixels = Convert.FromBase64String(png);
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        await storage.Settings.SaveAsync(new Dictionary<string, string> { ["app.capture_rich_text"] = "true" });
        var clipboard = new FakeClipboard();
        clipboard.Captures[1] = new(1, Html: html, Files: optionalFile is null ? null : [optionalFile], Image: pixels, Formats:
            [new("SnowShotScreenshotPlacement", new byte[] { 1 }), new("SnowShotScreenshotAppearance", new byte[] { 2 })],
            SourceApp: "snow_shot.exe");
        await using var capture = new CapturePipelineService(clipboard, storage.History, storage.Settings, profile.Clock);
        var saved = new TaskCompletionSource<CapturePipelineChange>(TaskCreationOptions.RunContinuationsAsynchronously);
        capture.Changed += change => saved.TrySetResult(change);
        Assert.True(capture.Enqueue(new(1)));

        var change = await saved.Task.WaitAsync(Deadline);
        Assert.Equal(CaptureChangeKind.Saved, change.Kind);
        var entry = Assert.IsType<ClipboardEntry>(await storage.History.GetAsync(change.Id));
        Assert.Equal(ClipboardContentType.Image, entry.ContentType);
        Assert.Equal("snow_shot.exe", entry.SourceApp);
        Assert.Equal("[Image Content]", entry.Preview);
        Assert.Null(entry.HtmlContent);
        Assert.Equal(pixels, await File.ReadAllBytesAsync(entry.Content));
        await Win32ClipboardCodecTests.OnSta(() =>
        {
            var image = WicClipboardCodec.DecodeBgra(pixels, (width, height) => width == 1 && height == 1, 4);
            Assert.True(image.HasValue);
            Assert.Equal((1, 1), (image.Value.Width, image.Value.Height));
        });
    }

    [Fact]
    public async Task Capture_applies_ignore_cleanup_autotag_and_dedup_before_notifying()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        await storage.Settings.SaveAsync(new Dictionary<string, string>
        {
            ["app.privacy_auto_tag_sensitive"] = "true",
            ["app.app_cleanup_policies"] = """
                [{"appName":"blocked","action":"ignore"},{"appName":"editor","action":"clean","cleanupRules":"^prefix: =>"}]
                """,
            ["app.cleanup_rules"] = "suffix$ =>"
        });

        var clipboard = new FakeClipboard();
        clipboard.Captures[1] = new(1, "blocked copy");
        clipboard.Captures[2] = new(200, "superseded copy");
        clipboard.Captures[3] = new(3, "prefix:test@example.comsuffix", SourceApp: "unsampled");
        clipboard.Captures[4] = new(4, "test@example.com");
        await using var capture = new CapturePipelineService(clipboard, storage.History, storage.Settings, profile.Clock);
        var changes = Channel.CreateUnbounded<CapturePipelineChange>();
        capture.Changed += change => changes.Writer.TryWrite(change);

        capture.IsPaused = true;
        Assert.False(capture.Enqueue(new(99)));
        capture.IsPaused = false;
        Assert.False(capture.Enqueue(new(98, IsSelfWrite: true)));
        Assert.True(capture.Enqueue(new(1, "blocked.exe")));
        Assert.True(capture.Enqueue(new(2)));
        Assert.True(capture.Enqueue(new(3, "editor.exe", @"C:\editor.exe")));
        Assert.True(capture.Enqueue(new(3, "editor.exe")));
        var first = await changes.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Equal(CaptureChangeKind.Saved, first.Kind);
        Assert.Equal(3u, first.Sequence);
        var item = Assert.IsType<ClipboardEntry>(await storage.History.GetAsync(first.Id));
        Assert.Equal("test@example.com", item.Content);
        Assert.Equal("editor.exe", item.SourceApp);
        Assert.Equal(@"C:\editor.exe", item.SourceAppPath);
        Assert.Equal("sensitive", Assert.Single(item.Tags));
        Assert.Equal(profile.Clock.UnixTimeMilliseconds, item.CreatedAt);

        profile.Clock.UnixTimeMilliseconds += 123;
        Assert.True(capture.Enqueue(new(4)));
        var recopy = await changes.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Equal(4u, recopy.Sequence);
        Assert.Equal(first.Id, recopy.Id);
        Assert.Equal(new uint[] { 1, 2, 3, 4 }, clipboard.Reads);
        var updated = Assert.Single((await storage.History.QueryAsync(new(IncludePayload: true))).Entries);
        Assert.Equal(item.CreatedAt, updated.CreatedAt);
        Assert.Equal(profile.Clock.UnixTimeMilliseconds, updated.SortAt);
    }

    [Fact]
    public async Task Capture_discards_pending_work_across_pause_and_keeps_session_writes_out_of_sqlite()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        await storage.Settings.SaveAsync(new Dictionary<string, string> { ["app.persistent"] = "false" });

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipboard = new FakeClipboard
        {
            ReadOverride = async (sequence, token) =>
            {
                if (sequence == 1)
                {
                    started.SetResult();
                    await resume.Task.WaitAsync(token);
                }
                return new(sequence, $"capture {sequence}");
            }
        };
        var session = new SessionClipboardHistory(storage.Settings, profile.Clock);
        await using var capture = new CapturePipelineService(clipboard, storage.History, storage.Settings, profile.Clock, session);
        var saved = new TaskCompletionSource<CapturePipelineChange>(TaskCreationOptions.RunContinuationsAsynchronously);
        capture.Changed += value => saved.TrySetResult(value);

        capture.Enqueue(new(1));
        await started.Task.WaitAsync(Deadline);
        capture.Enqueue(new(2));
        capture.IsPaused = true;
        capture.IsPaused = false;
        capture.Enqueue(new(3));
        resume.SetResult();

        var change = await saved.Task.WaitAsync(Deadline);
        Assert.Equal(CaptureChangeKind.Saved, change.Kind);
        Assert.Equal(3u, change.Sequence);
        Assert.True(change.Id < 0);
        Assert.Equal("capture 3", Assert.Single(session.Snapshot()).Content);
        Assert.Empty((await storage.History.QueryAsync(new())).Entries);
        Assert.Equal(new uint[] { 1, 3 }, clipboard.Reads);
    }

    [Fact]
    public async Task Sequential_paste_filters_its_write_and_one_matching_echo_from_the_recipient()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        await storage.Settings.SaveAsync(new Dictionary<string, string> { ["app.sequential_mode"] = "true" });
        var clipboard = new FakeClipboard();
        clipboard.Captures[2] = new(2, "paste echo") { SourceProcessId = Target.ProcessId };
        clipboard.Captures[3] = new(3, "paste echo") { SourceProcessId = Environment.ProcessId };
        clipboard.Captures[4] = new(4, "paste echo") { SourceProcessId = Target.ProcessId };
        var echoes = new ClipboardEchoGuard(profile.Clock);
        var queue = new PasteQueueService(storage.History, storage.Settings, clipboard,
            new Win32PastePayloadResolver(storage.Attachments), new FakeDispatcher(), echoes: echoes);
        long id = await storage.History.SaveAsync(new() { Content = "paste echo" });
        await using var capture = new CapturePipelineService(clipboard, storage.History, storage.Settings, profile.Clock, echoes: echoes);
        var events = Channel.CreateUnbounded<CapturePipelineChange>();
        capture.Changed += value => events.Writer.TryWrite(value);

        Assert.Equal(PasteOutcome.Pasted, await queue.PasteAsync(id, new(Target)));
        Assert.False(capture.Enqueue(new(1)));
        // Host notifications supply only the sequence. The STA read supplies the source PID.
        capture.Enqueue(new(2));
        capture.Enqueue(new(3));
        var fromHostEditor = await events.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Equal(3u, fromHostEditor.Sequence);
        capture.Enqueue(new(4));
        var independentRecopy = await events.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Equal(4u, independentRecopy.Sequence);
    }

    [Fact]
    public async Task Timer_expires_eligible_images_and_emits_a_typed_event()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        var clipboard = new FakeClipboard();
        long now = profile.Clock.UnixTimeMilliseconds;
        long id = await storage.History.SaveAsync(new()
        {
            ContentType = ClipboardContentType.Image, Content = @"C:\missing\old.png",
            CreatedAt = now - 25 * 3_600_000
        });
        await using var capture = new CapturePipelineService(clipboard, storage.History, storage.Settings, profile.Clock,
            sweepInterval: TimeSpan.FromMilliseconds(25));
        var change = new TaskCompletionSource<CapturePipelineChange>(TaskCreationOptions.RunContinuationsAsynchronously);
        capture.Changed += value => change.TrySetResult(value);
        var expired = await change.Task.WaitAsync(Deadline);
        Assert.Equal(CaptureChangeKind.ImageRetention, expired.Kind);
        Assert.Equal(1, expired.Removed);
        Assert.Null(await storage.History.GetAsync(id));
    }

    [Fact]
    public async Task Capture_reports_evictions_from_the_same_transaction_as_the_saved_item()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        await storage.Settings.SaveAsync(new Dictionary<string, string> { ["app.persistent_limit"] = "1" });
        long older = await storage.History.SaveAsync(new() { Content = "old" });
        profile.Clock.UnixTimeMilliseconds++;
        var clipboard = new FakeClipboard();
        clipboard.Captures[1] = new(1, "new");
        await using var capture = new CapturePipelineService(clipboard, storage.History, storage.Settings, profile.Clock);
        var changes = Channel.CreateUnbounded<CapturePipelineChange>();
        capture.Changed += change => changes.Writer.TryWrite(change);
        capture.Enqueue(new(1));

        var saved = await changes.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Equal(CaptureChangeKind.Saved, saved.Kind);
        Assert.NotNull(await storage.History.GetAsync(saved.Id));
        Assert.Null(await storage.History.GetAsync(older));
        var removed = await changes.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Equal(CaptureChangeKind.CountRetention, removed.Kind);
        Assert.Equal(1, removed.Removed);
    }

    [Fact]
    public async Task Paste_queue_reorders_and_serializes_fifo_dispatch_and_records_use()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        var clipboard = new FakeClipboard();
        var dispatcher = new FakeDispatcher();
        var queue = MakeQueue(storage, clipboard, dispatcher);
        long a = await storage.History.SaveAsync(new() { Content = "a" });
        long b = await storage.History.SaveAsync(new() { Content = "b" });
        long c = await storage.History.SaveAsync(new() { Content = "c" });
        long createdAt = profile.Clock.UnixTimeMilliseconds;
        profile.Clock.UnixTimeMilliseconds++;
        await storage.Settings.SaveAsync(new Dictionary<string, string> { ["app.move_to_top_after_paste"] = "true" });

        queue.Enqueue(a);
        queue.Enqueue(b);
        queue.Enqueue(c);
        queue.Reorder(2, 0);
        Assert.Equal(new[] { c, a, b }, queue.Items);
        Assert.Equal(c, queue.Pop());
        queue.Enqueue(c);
        queue.Reorder(0, 1);
        Assert.Equal(new[] { b, a, c }, queue.Items);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.Dispatch = async text =>
        {
            if (text == "b")
            {
                started.SetResult();
                await resume.Task;
            }
            return true;
        };
        var first = queue.PasteNextAsync(new(Target));
        await started.Task.WaitAsync(Deadline);
        var second = queue.PasteNextAsync(new(Target));
        Assert.False(second.IsCompleted);
        Assert.Equal("b", Assert.Single(clipboard.Writes).Text);
        resume.SetResult();
        Assert.Equal(PasteOutcome.Pasted, await first.WaitAsync(Deadline));
        Assert.Equal(PasteOutcome.Pasted, await second.WaitAsync(Deadline));
        Assert.Equal(new[] { "b", "a" }, clipboard.Writes.Select(write => write.Text));
        Assert.Equal(new[] { c }, queue.Items);
        queue.Reset();
        Assert.Equal(PasteOutcome.Empty, await queue.PasteNextAsync(new(Target)));
        Assert.Null(queue.Pop());

        var used = Assert.IsType<ClipboardEntry>(await storage.History.GetAsync(b));
        Assert.Equal(1, used.UseCount);
        Assert.Equal(profile.Clock.UnixTimeMilliseconds, used.LastUsedAt);
        Assert.Equal(used.LastUsedAt, used.SortAt);
        Assert.Equal(used.SortAt, used.Timestamp);
        Assert.Equal(createdAt, used.CreatedAt);
    }

    [Fact]
    public async Task Failed_input_keeps_payload_copy_only_skips_input_and_delete_after_paste_respects_protection()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        await storage.Settings.SaveAsync(new Dictionary<string, string> { ["app.delete_after_paste"] = "true" });
        var clipboard = new FakeClipboard();
        var dispatcher = new FakeDispatcher { Dispatch = _ => Task.FromResult(false) };
        var queue = MakeQueue(storage, clipboard, dispatcher);
        long id = await storage.History.SaveAsync(new()
        {
            ContentType = ClipboardContentType.RichText, Content = "Hello 世界",
            HtmlContent = RichClipboardFormats.Pack("<strong>Hello 世界</strong>", [new("Rich Text Format", new byte[] { 1, 2, 0 })])
        });
        long pinned = await storage.History.SaveAsync(new() { Content = "pinned", IsPinned = true });
        long tagged = await storage.History.SaveAsync(new() { Content = "tagged", Tags = ["work"] });
        queue.Enqueue(id);

        bool hidden = false;
        Assert.Equal(PasteOutcome.InputRejected, await queue.PasteNextAsync(new(Target, Transient: true,
            HidePopup: _ => { hidden = true; return Task.CompletedTask; })));
        Assert.False(hidden);
        Assert.Equal(new[] { id }, queue.Items);
        Assert.Equal(0, clipboard.Restores);
        Assert.Single(Assert.Single(clipboard.Writes).Formats!);
        Assert.Equal(0, (await storage.History.GetAsync(id))!.UseCount);

        Assert.Equal(PasteOutcome.Copied, await queue.PasteAsync(id, new(null, Plain: true, CopyOnly: true)));
        Assert.Null(clipboard.Writes.Last().Html);
        Assert.Null(clipboard.Writes.Last().Formats);
        Assert.Equal("Hello 世界", clipboard.Writes.Last().Text);
        Assert.Single(dispatcher.Calls);
        Assert.NotNull(await storage.History.GetAsync(id));

        dispatcher.Dispatch = _ => Task.FromResult(true);
        Assert.Equal(PasteOutcome.Pasted, await queue.PasteNextAsync(new(Target, Transient: true)));
        Assert.Equal(1, clipboard.Restores);
        Assert.Null(await storage.History.GetAsync(id));
        Assert.Empty(queue.Items);

        Assert.Equal(PasteOutcome.Pasted, await queue.PasteAsync(pinned, new(Target)));
        Assert.Equal(PasteOutcome.Pasted, await queue.PasteAsync(tagged, new(Target)));
        Assert.Equal(1, (await storage.History.GetAsync(pinned))!.UseCount);
        Assert.Equal(1, (await storage.History.GetAsync(tagged))!.UseCount);
    }

    [Fact]
    public async Task Image_click_dispatches_before_dismissing_and_only_copies_without_a_target()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        var clipboard = new FakeClipboard { CannotSnapshot = true };
        var dispatcher = new FakeDispatcher();
        var queue = MakeQueue(storage, clipboard, dispatcher);
        long id = await storage.History.SaveAsync(new()
        {
            ContentType = ClipboardContentType.Image,
            Content = "data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7"
        });
        var actions = new List<string>();
        dispatcher.Dispatch = text =>
        {
            Assert.Null(text);
            Assert.False(Assert.Single(clipboard.Writes).Image.IsEmpty);
            actions.Add("dispatch");
            return Task.FromResult(true);
        };
        Task Hide(CancellationToken _)
        {
            actions.Add("hide");
            return Task.CompletedTask;
        }

        Assert.Equal(PasteOutcome.Pasted, await queue.PasteAsync(id, new(Target, Transient: true, HidePopup: Hide)));
        Assert.Equal(new[] { "dispatch", "hide" }, actions);
        Assert.Equal((Target, PasteMethod.Auto, 1u, null), Assert.Single(dispatcher.Calls));
        Assert.Equal(PasteOutcome.Copied, await queue.PasteAsync(id, new(null, HidePopup: Hide)));
        Assert.Equal(PasteOutcome.Copied, await queue.PasteAsync(id, new(Target, CopyOnly: true, HidePopup: Hide)));
        Assert.Equal(new[] { "dispatch", "hide" }, actions);
        Assert.Single(dispatcher.Calls);
        Assert.Equal(1, (await storage.History.GetAsync(id))!.UseCount);
    }

    [Fact]
    public async Task Transient_paste_does_not_replace_a_newer_copy()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        var clipboard = new FakeClipboard();
        var dispatcher = new FakeDispatcher
        {
            Dispatch = async _ =>
            {
                await clipboard.WriteAsync(new(0, "user copied something new"));
                return true;
            }
        };
        var queue = MakeQueue(storage, clipboard, dispatcher);
        long id = await storage.History.SaveAsync(new() { Content = "temporary" });

        Assert.Equal(PasteOutcome.Pasted, await queue.PasteAsync(id, new(Target, Transient: true)));
        Assert.Equal(0, clipboard.Restores);
        Assert.Equal("user copied something new", clipboard.Writes.Last().Text);
    }

    [Fact]
    public async Task Deleting_a_pasted_image_keeps_the_published_file_drop_available_for_the_recipient()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        await storage.Settings.SaveAsync(new Dictionary<string, string> { ["app.delete_after_paste"] = "true" });
        const string gif = "data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7";
        long id = await storage.History.SaveAsync(new() { ContentType = ClipboardContentType.Image, Content = gif });
        string path = (await storage.History.GetAsync(id))!.Content;
        var clipboard = new FakeClipboard();
        var queue = MakeQueue(storage, clipboard, new FakeDispatcher());

        Assert.Equal(PasteOutcome.Pasted, await queue.PasteAsync(id, new(Target)));
        Assert.Equal(path, Assert.Single(Assert.Single(clipboard.Writes).Files!));
        Assert.Null(await storage.History.GetAsync(id));
        await storage.History.SweepAttachmentsAsync(durableOrphanCutoffUtc: DateTime.UtcNow.AddMinutes(1));
        Assert.True(File.Exists(path));

        profile.Clock.UnixTimeMilliseconds += 120_001;
        await storage.History.SweepAttachmentsAsync(durableOrphanCutoffUtc: DateTime.UtcNow.AddMinutes(1));
        Assert.False(File.Exists(path));
    }

    private static PasteQueueService MakeQueue(TierStorage storage, FakeClipboard clipboard, FakeDispatcher dispatcher) =>
        new(storage.History, storage.Settings, clipboard, new Win32PastePayloadResolver(storage.Attachments), dispatcher);

    private sealed class FakeClipboard : ITransientClipboardPort
    {
        public Dictionary<uint, ClipboardSnapshot> Captures { get; } = [];
        public ConcurrentQueue<uint> Reads { get; } = new();
        public ConcurrentQueue<ClipboardSnapshot> Writes { get; } = new();
        public Func<uint, CancellationToken, Task<ClipboardSnapshot?>>? ReadOverride { get; init; }
        public int Restores { get; private set; }
        public bool CannotSnapshot { get; init; }
        private uint sequence;

        public Task<ClipboardSnapshot?> ReadAsync(uint expected, CancellationToken cancellationToken = default)
        {
            Reads.Enqueue(expected);
            return ReadOverride?.Invoke(expected, cancellationToken) ?? Task.FromResult(Captures.GetValueOrDefault(expected));
        }

        public Task<uint> WriteAsync(ClipboardSnapshot payload, CancellationToken cancellationToken = default)
        {
            Writes.Enqueue(payload);
            return Task.FromResult(++sequence);
        }

        public async Task<ITransientClipboardWrite> WriteTransientAsync(ClipboardSnapshot payload, CancellationToken cancellationToken = default) =>
            CannotSnapshot ? throw new IOException("Unsupported clipboard format in the snapshot.") :
                new Restore(this, await WriteAsync(payload, cancellationToken));

        private sealed class Restore(FakeClipboard owner, uint sequence) : ITransientClipboardWrite
        {
            public uint Sequence => sequence;
            public Task RestoreIfCurrentAsync()
            {
                if (owner.sequence == sequence)
                    owner.Restores++;
                return Task.CompletedTask;
            }
        }
    }

    private sealed class FakeDispatcher : IPasteDispatcher
    {
        public List<(PasteTarget Target, PasteMethod Method, uint Sequence, string? Text)> Calls { get; } = [];
        public Func<string?, Task<bool>> Dispatch { get; set; } = _ => Task.FromResult(true);

        public Task<bool> PasteAsync(PasteTarget target, PasteMethod method, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The queue must communicate the published sequence.");

        public Task<bool> PasteAsync(PasteTarget target, PasteMethod method, uint sequence, string? text,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((target, method, sequence, text));
            return Dispatch(text);
        }
    }
}
