#include "MouseGesture.h"

namespace yequ
{
    static_assert(std::atomic_bool::is_always_lock_free && std::atomic_size_t::is_always_lock_free &&
        std::atomic_uint64_t::is_always_lock_free);

    thread_local MouseGestureHook* MouseGestureHook::active_ = nullptr;

    MouseGestureHook::MouseGestureHook(HWND window)
        : window_(window), ready_(CreateEventW(nullptr, TRUE, FALSE, nullptr)),
          stop_(CreateEventW(nullptr, TRUE, FALSE, nullptr))
    {
        if (!ready_ || !stop_) Win32Error("CreateEvent(mouse hook)");
        worker_ = std::thread([this] { Run(); });
        WaitForSingleObject(ready_.get(), INFINITE);
    }

    MouseGestureHook::~MouseGestureHook()
    {
        SetEvent(stop_.get());
        worker_.join();
    }

    void MouseGestureHook::Enable(bool enabled) noexcept
    {
        // Changing the epoch invalidates any callback already in flight.
        epoch_.store((epoch_.load() & ~std::uint64_t{1}) + 2 + (enabled ? 1 : 0));
    }

    void MouseGestureHook::Run() noexcept
    {
        MSG message{};
        PeekMessageW(&message, nullptr, 0, 0, PM_NOREMOVE);
        active_ = this;
        const auto hook = SetWindowsHookExW(WH_MOUSE_LL, Filter, GetModuleHandleW(nullptr), 0);
        if (!hook) error_ = GetLastError();
        held_.store(GetAsyncKeyState(VK_RBUTTON) < 0);
        SetEvent(ready_.get());

        if (hook)
        {
            const HANDLE stop = stop_.get();
            while (MsgWaitForMultipleObjectsEx(1, &stop, INFINITE, QS_ALLINPUT, MWMO_INPUTAVAILABLE) == WAIT_OBJECT_0 + 1)
            {
                if (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE))
                {
                    TranslateMessage(&message);
                    DispatchMessageW(&message);
                }
            }
            UnhookWindowsHookEx(hook);
        }
        active_ = nullptr;
    }

    void MouseGestureHook::Observe(WPARAM message, const MSLLHOOKSTRUCT& mouse) noexcept
    {
        if (mouse.flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) return;
        const auto epoch = epoch_.load();
        MouseEvent event;
        switch (message)
        {
        case WM_RBUTTONDOWN: held_.store(true); event = MouseEvent::Down; break;
        case WM_RBUTTONUP: held_.store(false); event = MouseEvent::Up; break;
        case WM_MOUSEMOVE:
            if (!held_.load()) return;
            event = MouseEvent::Move;
            break;
        default: return;
        }
        if (!(epoch & 1)) return;

        const auto now = GetTickCount64();
        const auto age = static_cast<DWORD>(now) - mouse.time;
        const auto timestamp = now >= age ? now - age : now;
        queue_.Push({ event, mouse.pt, timestamp, event == MouseEvent::Down ? GetForegroundWindow() : nullptr, epoch });
        if (!wakePosted_.exchange(true) && !PostMessageW(window_, MouseObservationMessageId, 0, 0))
            wakePosted_.store(false);
    }

    LRESULT CALLBACK MouseGestureHook::Filter(int code, WPARAM message, LPARAM data)
    {
        if (code == HC_ACTION && active_)
            active_->Observe(message, *reinterpret_cast<const MSLLHOOKSTRUCT*>(data));
        return CallNextHookEx(nullptr, code, message, data);
    }
}
