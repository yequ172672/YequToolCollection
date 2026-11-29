using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Services;

public interface IPinManager
{
    IReadOnlyList<PinItemState> History { get; }
    Task<PinItemState> PinAsync(CaptureResult capture, CancellationToken cancellationToken);
    Task RestoreAsync(PinItemState item, CancellationToken cancellationToken);
    void Close(Guid id);
}
