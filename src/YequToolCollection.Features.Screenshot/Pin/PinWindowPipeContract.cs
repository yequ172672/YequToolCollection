using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Pin;

public enum PinWindowOperation { Open, Update, Close }

public sealed record PinWindowRequest(int Version, PinWindowOperation Operation, Guid Id, PinItemState? State);
public sealed record PinWindowResponse(int Version, bool Success, string? Error);

// Future clients exchange one UTF-8 JSON request and response per connection, each
// prefixed with a 32-bit little-endian byte length. The pipe belongs to the current user.
public static class PinWindowPipeContract
{
    public const int Version = 1;
    public const int MaximumMessageBytes = 64 * 1024;
    public const string NamePrefix = "YequToolCollection.Screenshot.Pins.";
}

public interface IPinWindowPipeClient
{
    Task<PinWindowResponse> SendAsync(PinWindowRequest request, CancellationToken cancellationToken);
}
