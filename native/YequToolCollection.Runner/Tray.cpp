#include "Runner.h"
#include <windowsx.h>

namespace yequ
{
    Tray::Tray(HWND window)
    {
        icon_.cbSize = sizeof(icon_);
        icon_.hWnd = window;
        icon_.uID = 1;
        icon_.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
        icon_.uCallbackMessage = TrayMessageId;
        icon_.hIcon = LoadIconW(GetModuleHandleW(nullptr), MAKEINTRESOURCEW(101));
        Replace({}, L"YequToolCollection");
        Restore();
    }

    Tray::~Tray()
    {
        Shell_NotifyIconW(NIM_DELETE, &icon_);
    }

    void Tray::Restore()
    {
        if (Shell_NotifyIconW(NIM_ADD, &icon_))
        {
            icon_.uVersion = NOTIFYICON_VERSION_4;
            Shell_NotifyIconW(NIM_SETVERSION, &icon_);
        }
    }

    void Tray::Replace(std::vector<TrayItem> items, std::wstring_view tooltip, TrayLabels labels)
    {
        items_ = std::move(items);
        labels_ = std::move(labels);
        const size_t length = std::min(tooltip.size(), std::size(icon_.szTip) - 1);
        std::copy_n(tooltip.begin(), length, icon_.szTip);
        icon_.szTip[length] = L'\0';
        Shell_NotifyIconW(NIM_MODIFY, &icon_);
    }

    std::optional<TrayItem> Tray::Handle(WPARAM wparam, LPARAM notification)
    {
        switch (LOWORD(notification))
        {
        case WM_LBUTTONDBLCLK:
        case NIN_KEYSELECT: return TrayItem{ labels_.settings, {}, {} };
        case WM_CONTEXTMENU: break;
        default: return std::nullopt;
        }

        HMENU menu = CreatePopupMenu();
        if (!menu) return std::nullopt;
        auto items = items_; // TrackPopupMenu pumps messages that can replace the live list.
        const std::vector<TrayItem> standard = {
            { labels_.settings, {}, {} },
            { labels_.about, { L"OpenSettings", {}, L"about" }, {} },
            { labels_.exit, { L"Shutdown", {}, {} }, {} }
        };
        for (size_t index = 0; index < items.size(); ++index)
        {
            const auto& entry = items[index];
            AppendMenuW(menu, MF_STRING | (entry.enabled ? 0 : MF_GRAYED) | (entry.checked ? MF_CHECKED : 0),
                index + 1, entry.label.c_str());
        }
        if (!items.empty()) AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
        for (const auto& entry : standard)
        {
            items.push_back(entry);
            AppendMenuW(menu, MF_STRING, items.size(), entry.label.c_str());
        }

        POINT point{ GET_X_LPARAM(wparam), GET_Y_LPARAM(wparam) };
        if (point.x == -1 && point.y == -1) GetCursorPos(&point);
        SetForegroundWindow(icon_.hWnd);
        const UINT selected = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_NONOTIFY,
            point.x, point.y, icon_.hWnd, nullptr);
        DestroyMenu(menu);
        PostMessageW(icon_.hWnd, WM_NULL, 0, 0);
        return selected > 0 && selected <= items.size() ? std::optional(items[selected - 1]) : std::nullopt;
    }
}
