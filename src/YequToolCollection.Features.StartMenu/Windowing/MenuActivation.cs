namespace YequToolCollection.Features.StartMenu.Windowing;

internal sealed class MenuActivation
{
    private long opening;
    private bool ready;
    private bool ownedForeground;

    internal void Begin()
    {
        opening++;
        ready = false;
        ownedForeground = false;
    }

    internal void End() => Begin();

    internal void Reveal(bool foreground)
    {
        ready = true;
        ownedForeground = foreground;
    }

    internal void ObserveActivation(bool foreground)
    {
        if (ready && foreground) ownedForeground = true;
    }

    internal long? QueueDismissal() => ready && ownedForeground ? opening : null;

    internal bool ShouldDismiss(long request, bool menuVisible, bool dialogOpen, bool menuHasForeground) =>
        request == opening && ready && ownedForeground && menuVisible && !dialogOpen && !menuHasForeground;
}
