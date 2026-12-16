#include "Runner.h"

#include <set>

namespace yequ
{
    thread_local Hotkeys* Hotkeys::active_ = nullptr;

    Hotkeys::Hotkeys(RegisterChord registerChord, UnregisterChord unregisterChord)
        : registerChord_(std::move(registerChord)), unregisterChord_(std::move(unregisterChord))
    {
    }

    Hotkeys::Hotkeys(HWND hwnd, std::function<std::optional<Target>()> freeze)
        : Hotkeys([hwnd](int id, unsigned modifiers, unsigned key)
          {
              return RegisterHotKey(hwnd, id, modifiers | MOD_NOREPEAT, key) ? ERROR_SUCCESS : GetLastError();
          }, [hwnd](int id) { UnregisterHotKey(hwnd, id); })
    {
        hwnd_ = hwnd;
        freeze_ = std::move(freeze);
        ready_.reset(CreateEventW(nullptr, TRUE, FALSE, nullptr));
        stop_.reset(CreateEventW(nullptr, TRUE, FALSE, nullptr));
        if (!ready_ || !stop_) Win32Error("CreateEvent(keyboard hook)");
        worker_ = std::thread([this] { RunHook(); });
        WaitForSingleObject(ready_.get(), INFINITE);
        if (hookError_ != ERROR_SUCCESS)
        {
            SetEvent(stop_.get());
            worker_.join();
            Win32Error("SetWindowsHookEx", hookError_);
        }
    }

    Hotkeys::~Hotkeys()
    {
        if (worker_.joinable())
        {
            SetEvent(stop_.get());
            worker_.join();
        }
        Clear();
    }

    void Hotkeys::RunHook() noexcept
    {
        MSG message{};
        PeekMessageW(&message, nullptr, 0, 0, PM_NOREMOVE);
        active_ = this;
        const auto hook = SetWindowsHookExW(WH_KEYBOARD_LL, Filter, GetModuleHandleW(nullptr), 0);
        if (!hook)
        {
            hookError_ = GetLastError();
        }
        else
        {
            for (unsigned key = 8; key <= 254; ++key)
                if (key != VK_SHIFT && key != VK_CONTROL && key != VK_MENU && GetAsyncKeyState(static_cast<int>(key)) < 0)
                    state_.Process(key, true, false, false, false, true);
        }
        SetEvent(ready_.get());

        if (hook)
        {
            const HANDLE stop = stop_.get();
            while (MsgWaitForMultipleObjectsEx(1, &stop, INFINITE, QS_ALLINPUT, MWMO_INPUTAVAILABLE) == WAIT_OBJECT_0 + 1)
            {
                while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE))
                {
                    TranslateMessage(&message);
                    DispatchMessageW(&message);
                }
            }
            UnhookWindowsHookEx(hook);
        }
        active_ = nullptr;
    }

    void Hotkeys::ResetGestureState() noexcept
    {
        resetSerial_.fetch_add(1, std::memory_order_release);
    }

    void Hotkeys::Replace(std::vector<HotkeyBinding> bindings, std::wstring bareWin, std::wstring winV, bool recording)
    {
        std::set<std::pair<unsigned, unsigned>> chords;
        for (auto& binding : bindings)
        {
            if (binding.modifiers > 15 || !binding.key || binding.key > 254 ||
                !chords.emplace(binding.modifiers, binding.key).second)
                throw std::invalid_argument("Invalid or duplicate hotkey.");

            const auto existing = std::ranges::find_if(bindings_, [&](const auto& current)
            {
                return current.modifiers == binding.modifiers && current.key == binding.key;
            });
            if (existing != bindings_.end()) binding.registration = existing->registration;
        }

        std::vector<int> added;
        added.reserve(bindings.size());
        try
        {
            for (auto& binding : bindings)
            {
                if (binding.registration) continue;
                do
                {
                    nextId_ = nextId_ % 0xbfff + 1;
                } while (!Pressed(nextId_).empty() || std::ranges::find(added, nextId_) != added.end());
                const auto error = registerChord_(nextId_, binding.modifiers, binding.key);
                if (error != ERROR_SUCCESS)
                {
                    if (error == ERROR_HOTKEY_ALREADY_REGISTERED && binding.modifiers == MOD_ALT && binding.key == VK_SPACE)
                        throw std::runtime_error("Alt+Space is already registered.");
                    Win32Error("RegisterHotKey", error);
                }
                added.push_back(nextId_);
                binding.registration = nextId_;
            }
        }
        catch (...)
        {
            for (int registration : added) unregisterChord_(registration);
            throw;
        }

        for (const auto& binding : bindings_)
            if (!chords.contains({ binding.modifiers, binding.key })) unregisterChord_(binding.registration);
        const bool cancelCandidate = recording || bareWin_ != bareWin || winV_ != winV;
        bindings_ = std::move(bindings);
        bareWin_ = std::move(bareWin);
        winV_ = std::move(winV);
        bareWinEnabled_.store(!bareWin_.empty(), std::memory_order_relaxed);
        winVEnabled_.store(!winV_.empty(), std::memory_order_relaxed);
        recording_.store(recording, std::memory_order_relaxed);
        if (cancelCandidate) cancelSerial_.fetch_add(1, std::memory_order_release);
    }

    void Hotkeys::Clear()
    {
        Replace({}, {}, {}, false);
    }

    std::wstring Hotkeys::Pressed(int registration) const
    {
        const auto binding = std::ranges::find(bindings_, registration, &HotkeyBinding::registration);
        return binding == bindings_.end() ? std::wstring{} : binding->id;
    }

    const std::wstring& Hotkeys::Pressed(Gesture gesture) const
    {
        return gesture == Gesture::BareWin ? bareWin_ : winV_;
    }

    LRESULT CALLBACK Hotkeys::Filter(int code, WPARAM message, LPARAM data)
    {
        if (code >= 0 && active_)
        {
            if (const auto reset = active_->resetSerial_.load(std::memory_order_acquire);
                reset != active_->seenResetSerial_)
            {
                active_->seenResetSerial_ = reset;
                active_->seenCancelSerial_ = active_->cancelSerial_.load(std::memory_order_acquire);
                active_->state_.Reset();
            }
            else if (const auto cancel = active_->cancelSerial_.load(std::memory_order_acquire);
                cancel != active_->seenCancelSerial_)
            {
                active_->seenCancelSerial_ = cancel;
                active_->state_.CancelCandidate();
            }

            const auto& key = *reinterpret_cast<const KBDLLHOOKSTRUCT*>(data);
            const bool injected = (key.flags & LLKHF_INJECTED) != 0;
            if (!injected)
            {
                active_->state_.Reconcile([](unsigned vk)
                {
                    return GetAsyncKeyState(static_cast<int>(vk)) < 0;
                });
            }
            const auto decision = active_->state_.Process(key.vkCode, !(key.flags & LLKHF_UP),
                injected, active_->bareWinEnabled_.load(std::memory_order_relaxed),
                active_->winVEnabled_.load(std::memory_order_relaxed),
                active_->recording_.load(std::memory_order_relaxed));
            if (decision.maskWinRelease)
            {
                INPUT sequence[3]{};
                for (auto& input : sequence) input.type = INPUT_KEYBOARD;
                sequence[0].ki.wVk = sequence[1].ki.wVk = 0xe8;
                sequence[1].ki.dwFlags = KEYEVENTF_KEYUP;
                sequence[2].ki.wVk = static_cast<WORD>(key.vkCode);
                sequence[2].ki.wScan = static_cast<WORD>(key.scanCode ? key.scanCode
                    : MapVirtualKeyW(key.vkCode, MAPVK_VK_TO_VSC));
                sequence[2].ki.dwFlags = KEYEVENTF_KEYUP | KEYEVENTF_EXTENDEDKEY;
                if (SendInput(3, sequence, sizeof(INPUT)) != 3)
                    return CallNextHookEx(nullptr, code, message, data);
            }
            if (decision.activate == Gesture::WinV)
            {
                INPUT disarm[2]{};
                for (auto& input : disarm) input.type = INPUT_KEYBOARD;
                disarm[0].ki.wVk = disarm[1].ki.wVk = 0xe8;
                disarm[1].ki.dwFlags = KEYEVENTF_KEYUP;
                SendInput(2, disarm, sizeof(INPUT));
                const auto target = active_->freeze_().value_or(Target{});
                PostMessageW(active_->hwnd_, WinVMessageId, target.pid, reinterpret_cast<LPARAM>(target.hwnd));
            }
            else if (decision.activate)
                PostMessageW(active_->hwnd_, KeyboardMessageId, static_cast<WPARAM>(*decision.activate), 0);
            if (decision.suppress) return 1;
        }
        return CallNextHookEx(nullptr, code, message, data);
    }
}
