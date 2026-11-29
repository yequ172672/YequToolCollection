namespace YequToolCollection.Features.Clipboard.Core;

public static class PasteTargetPolicy
{
    private static readonly string[] ChatClients = ["qq", "telegram", "wechat", "weixin", "txplatform"];

    public static PasteMethod Resolve(PasteMethod method, string? windowClass, string? executable, bool clipboardOnly = false)
    {
        if (method != PasteMethod.Auto)
            return method;

        string app = Path.GetFileName(executable) ?? "";
        if (Contains(windowClass, "ConsoleWindowClass") || Contains(windowClass, "CASCADIA_HOSTING_WINDOW_CLASS") ||
            Contains(app, "windowsterminal"))
            return PasteMethod.CtrlShiftV;

        if (clipboardOnly || Contains(windowClass, "Chrome_WidgetWin") || ChatClients.Any(client => Contains(app, client)))
            return PasteMethod.CtrlV;

        return PasteMethod.ShiftInsert;
    }

    private static bool Contains(string? value, string part) =>
        value?.Contains(part, StringComparison.OrdinalIgnoreCase) == true;
}
