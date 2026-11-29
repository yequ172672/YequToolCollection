using System.Security.Cryptography;

namespace YequToolCollection.Features.Clipboard.Core;

/// <summary>Suppresses our write and one matching echo from the sequential paste recipient.</summary>
public sealed class ClipboardEchoGuard(IClock clock)
{
    private const long EchoWindowMilliseconds = 500;
    private readonly object gate = new();
    private uint? ownSequence;
    private Echo? pending;

    public void Remember(uint sequence, ClipboardSnapshot payload, PasteTarget? sequentialTarget)
    {
        var next = sequentialTarget is { } target
            ? new Echo(target, Fingerprint(payload), clock.UnixTimeMilliseconds)
            : null;
        lock (gate)
        {
            ownSequence = sequence;
            pending = next;
        }
    }

    public void CancelEcho(uint sequence)
    {
        lock (gate)
            if (ownSequence == sequence)
                pending = null;
    }

    public bool IsSelfWrite(uint sequence)
    {
        lock (gate)
            return ownSequence == sequence;
    }

    public bool ConsumeEcho(ClipboardSnapshot snapshot, ClipboardChange change)
    {
        Echo echo;
        lock (gate)
        {
            if (pending is not { } current)
                return false;
            long elapsed = clock.UnixTimeMilliseconds - current.At;
            if (elapsed is < 0 or > EchoWindowMilliseconds)
            {
                pending = null;
                return false;
            }
            echo = current;
        }

        string? source = change.SourceAppPath ?? snapshot.SourceAppPath;
        int sourcePid = change.SourceProcessId != 0 ? change.SourceProcessId : snapshot.SourceProcessId;
        bool sameSource = sourcePid != 0
            ? sourcePid == echo.Target.ProcessId
            : source is not null && source.Equals(echo.Target.ExecutablePath, StringComparison.OrdinalIgnoreCase);
        if (!sameSource || echo.Fingerprint != Fingerprint(snapshot))
            return false;

        lock (gate)
        {
            if (!ReferenceEquals(pending, echo))
                return false;
            pending = null;
            return true;
        }
    }

    private static string Fingerprint(ClipboardSnapshot payload)
    {
        if (payload.Files is { Count: > 0 } files)
            return "file:" + string.Join('\0', files);
        if (payload.Text.Length != 0)
        {
            string text = ContentPolicy.NormalizeLineEndings(payload.Text);
            if (payload.Html is { } html)
                text += '\0' + ContentPolicy.NormalizeLineEndings(RichClipboardFormats.SelectedHtml(html));
            return "text:" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
        }
        if (!payload.Image.IsEmpty)
            return "image:" + Convert.ToHexString(SHA256.HashData(payload.Image.Span));
        return "html:" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload.Html ?? "")));
    }

    private sealed record Echo(PasteTarget Target, string Fingerprint, long At);
}
