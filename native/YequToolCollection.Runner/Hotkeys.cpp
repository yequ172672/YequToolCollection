#include "Runner.h"

#include <set>

namespace yequ
{
    Hotkeys* Hotkeys::active_ = nullptr;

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
        hook_ = SetWindowsHookExW(WH_KEYBOARD_LL, Filter, GetModuleHandleW(nullptr), 0);
        if (!hook_) Win32Error("SetWindowsHookEx");
        for (unsigned key = 8; key <= 254; ++key)
            if (key != VK_SHIFT && key != VK_CONTROL && key != VK_MENU && GetAsyncKeyState(static_cast<int>(key)) < 0)
                state_.Process(key, true, false, false, false, true);
        active_ = this;
    }

    Hotkeys::~Hotkeys()
    {
        if (hook_)
        {
            active_ = nullptr;
            UnhookWindowsHookEx(hook_);
        }
        Clear();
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
        if (recording || bareWin_ != bareWin || winV_ != winV) state_.CancelCandidate();
        bindings_ = std::move(bindings);
        bareWin_ = std::move(bareWin);
        winV_ = std::move(winV);
        recording_ = recording;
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
            const auto& key = *reinterpret_cast<const KBDLLHOOKSTRUCT*>(data);
            const auto decision = active_->state_.Process(key.vkCode, !(key.flags & LLKHF_UP),
                (key.flags & LLKHF_INJECTED) != 0, !active_->bareWin_.empty(), !active_->winV_.empty(),
                active_->recording_);
            if (decision.maskWinRelease)
            {
                INPUT sequence[3]{};
                for (auto& input : sequence) input.type = INPUT_KEYBOARD;
                sequence[0].ki.wVk = sequence[1].ki.wVk = 0xe8;
                sequence[1].ki.dwFlags = KEYEVENTF_KEYUP;
                sequence[2].ki.wVk = static_cast<WORD>(key.vkCode);
                sequence[2].ki.dwFlags = KEYEVENTF_KEYUP | KEYEVENTF_EXTENDEDKEY;
                if (SendInput(3, sequence, sizeof(INPUT)) != 3)
                    return CallNextHookEx(nullptr, code, message, data);
            }
            if (decision.activate == Gesture::WinV)
            {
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
