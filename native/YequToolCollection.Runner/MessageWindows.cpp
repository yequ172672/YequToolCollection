#include "Runner.h"

namespace yequ
{
    MessageWindows::MessageWindows(Callback callback) : callback_(std::move(callback))
    {
        WNDCLASSW type{};
        type.lpfnWndProc = Procedure;
        type.hInstance = GetModuleHandleW(nullptr);
        type.lpszClassName = L"YequToolCollection.Runner";
        if (!RegisterClassW(&type) && GetLastError() != ERROR_CLASS_ALREADY_EXISTS) Win32Error("RegisterClass");
        input_ = CreateWindowExW(0, type.lpszClassName, L"YequToolCollection.Messages", 0, 0, 0, 0, 0,
            HWND_MESSAGE, nullptr, type.hInstance, this);
        if (!input_) Win32Error("Create message-only window");
        broadcast_ = CreateWindowExW(WS_EX_TOOLWINDOW, type.lpszClassName, L"YequToolCollection", WS_POPUP,
            0, 0, 0, 0, nullptr, nullptr, type.hInstance, this);
        if (!broadcast_)
        {
            const DWORD error = GetLastError();
            DestroyWindow(input_);
            Win32Error("Create broadcast window", error);
        }
    }

    MessageWindows::~MessageWindows()
    {
        DestroyWindow(broadcast_);
        DestroyWindow(input_);
    }

    LRESULT CALLBACK MessageWindows::Procedure(HWND hwnd, UINT message, WPARAM wparam, LPARAM lparam)
    {
        if (message == WM_NCCREATE)
        {
            const auto create = reinterpret_cast<const CREATESTRUCTW*>(lparam);
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(create->lpCreateParams));
        }
        if (auto* self = reinterpret_cast<MessageWindows*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA)))
        {
            try
            {
                if (auto result = self->callback_(hwnd, message, wparam, lparam)) return *result;
            }
            catch (...)
            {
                OutputDebugStringW(L"YequToolCollection Runner message handler failed.\n");
            }
        }
        return DefWindowProcW(hwnd, message, wparam, lparam);
    }
}
