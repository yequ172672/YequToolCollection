#pragma once

#include <windows.h>
#include <shellapi.h>

#include <algorithm>
#include <atomic>
#include <filesystem>
#include <functional>
#include <memory>
#include <optional>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <utility>
#include <vector>

namespace yequ
{
    class Handle
    {
    public:
        explicit Handle(HANDLE value = nullptr) noexcept : value_(value) {}
        ~Handle() { reset(); }
        Handle(Handle&& other) noexcept : value_(std::exchange(other.value_, nullptr)) {}
        Handle& operator=(Handle&& other) noexcept
        {
            if (this != &other) reset(std::exchange(other.value_, nullptr));
            return *this;
        }
        HANDLE get() const noexcept { return value_; }
        explicit operator bool() const noexcept { return value_ && value_ != INVALID_HANDLE_VALUE; }
        void reset(HANDLE value = nullptr) noexcept
        {
            if (*this) CloseHandle(value_);
            value_ = value;
        }

    private:
        HANDLE value_;
    };

    [[noreturn]] void Win32Error(const char* operation, DWORD error = GetLastError());
    std::wstring UserSid(DWORD pid = GetCurrentProcessId());
    std::wstring PipePath(std::wstring_view name);
    std::wstring ExecutablePath();
    std::wstring Quote(std::wstring_view argument);

    struct Activation
    {
        std::wstring kind = L"OpenSettings";
        std::wstring module;
        std::wstring command;
    };

    struct LaunchOptions
    {
        std::filesystem::path profile;
        Activation activation;
        bool background = false;
        bool quiet = false;
        bool maintenance = false;
        std::vector<std::wstring> arguments;
        static LaunchOptions Parse(int count, wchar_t* const* args);
    };

    struct PipeIdentity
    {
        std::wstring sid;
        DWORD session = 0;
        std::wstring name;
    };

    struct Instance : PipeIdentity
    {
        Instance();
        ~Instance();
        Handle mutex;
        bool primary = false;
    };

    bool ForwardActivation(const Instance& instance, const Activation& activation);
    int RunMaintenance(const LaunchOptions& options, const std::filesystem::path& legacyHost);

    constexpr UINT DispatchMessageId = WM_APP + 1;
    constexpr UINT KeyboardMessageId = WM_APP + 2;
    constexpr UINT TrayMessageId = WM_APP + 3;
    constexpr UINT MouseObservationMessageId = WM_APP + 4;
    constexpr UINT WinVMessageId = WM_APP + 5;

    class MessageWindows
    {
    public:
        using Callback = std::function<std::optional<LRESULT>(HWND, UINT, WPARAM, LPARAM)>;
        explicit MessageWindows(Callback callback);
        ~MessageWindows();
        HWND input() const { return input_; }
        HWND broadcast() const { return broadcast_; }

    private:
        static LRESULT CALLBACK Procedure(HWND hwnd, UINT message, WPARAM wparam, LPARAM lparam);
        Callback callback_;
        HWND input_ = nullptr, broadcast_ = nullptr;
    };

    struct Target
    {
        HWND hwnd;
        DWORD pid;
    };

    struct MouseHoldSettings;

    class Foreground
    {
    public:
        explicit Foreground(std::function<bool(DWORD)> isChild);
        ~Foreground();
        std::optional<Target> CurrentExternal() const;
        std::optional<Target> Freeze();
        bool IsValid(Target target) const;
        std::optional<Target> MouseTarget(HWND hwnd, const MouseHoldSettings& settings) const;

    private:
        static void CALLBACK OnEvent(HWINEVENTHOOK, DWORD, HWND, LONG, LONG, DWORD, DWORD);
        std::optional<Target> ExternalTarget(HWND hwnd) const;
        void Observe(HWND hwnd);
        static Foreground* active_;
        HWINEVENTHOOK hook_ = nullptr;
        std::function<bool(DWORD)> isChild_;
        std::optional<Target> last_;
    };

    class ClipboardListener
    {
    public:
        explicit ClipboardListener(HWND window);
        ~ClipboardListener();
        static DWORD Sequence();

    private:
        HWND window_;
    };

    enum class Gesture { BareWin, WinV };

    struct KeyDecision
    {
        bool suppress = false;
        std::optional<Gesture> activate;
        bool maskWinRelease = false;
    };

    class KeyboardGestureState
    {
    public:
        KeyDecision Process(unsigned key, bool pressed, bool injected, bool bareWin, bool winV, bool recording);
        void CancelCandidate() noexcept { candidate_ = false; }
        void Reset() noexcept;

        template <typename IsDown>
        void Reconcile(IsDown&& isDown) noexcept
        {
            for (unsigned vk = 0; vk < std::size(down_); ++vk)
            {
                if (!down_[vk] || (vk == 'V' && consumedV_)) continue;
                if (!isDown(vk))
                {
                    down_[vk] = false;
                    --downCount_;
                }
            }
            if (!down_[VK_LWIN] && !down_[VK_RWIN])
            {
                candidate_ = false;
                maskRelease_ = false;
            }
            for (const unsigned mod : { VK_LSHIFT, VK_RSHIFT, VK_LCONTROL, VK_RCONTROL, VK_LMENU, VK_RMENU })
            {
                if (!down_[mod] && isDown(mod))
                {
                    down_[mod] = true;
                    ++downCount_;
                }
            }
        }

    private:
        bool NonWinModifierDown() const noexcept;

        bool down_[256]{};
        unsigned downCount_ = 0;
        bool candidate_ = false, consumedV_ = false, maskRelease_ = false;
    };

    struct HotkeyBinding
    {
        std::wstring id;
        unsigned modifiers, key;
        int registration = 0;
    };

    class Hotkeys
    {
    public:
        using RegisterChord = std::function<DWORD(int, unsigned, unsigned)>;
        using UnregisterChord = std::function<void(int)>;
        Hotkeys(HWND hwnd, std::function<std::optional<Target>()> freeze);
        Hotkeys(RegisterChord registerChord, UnregisterChord unregisterChord);
        ~Hotkeys();
        void Replace(std::vector<HotkeyBinding> bindings, std::wstring bareWin, std::wstring winV, bool recording);
        void Clear();
        void ResetGestureState() noexcept;
        std::wstring Pressed(int registration) const;
        const std::wstring& Pressed(Gesture gesture) const;
        bool BareWinEnabled() const { return !bareWin_.empty(); }

    private:
        static LRESULT CALLBACK Filter(int code, WPARAM message, LPARAM data);
        void RunHook() noexcept;
        HWND hwnd_ = nullptr;
        std::function<std::optional<Target>()> freeze_;
        RegisterChord registerChord_;
        UnregisterChord unregisterChord_;
        Handle ready_, stop_;
        std::thread worker_;
        DWORD hookError_ = ERROR_SUCCESS;
        int nextId_ = 0;
        static thread_local Hotkeys* active_;
        KeyboardGestureState state_;
        std::vector<HotkeyBinding> bindings_;
        std::wstring bareWin_, winV_;
        std::atomic_bool bareWinEnabled_ = false, winVEnabled_ = false, recording_ = false;
        std::atomic_uint64_t cancelSerial_ = 0, resetSerial_ = 0;
        std::uint64_t seenCancelSerial_ = 0, seenResetSerial_ = 0;
    };

    struct TrayItem
    {
        std::wstring label;
        Activation activation;
        std::optional<std::pair<std::wstring, bool>> pause;
        bool enabled = true, checked = false;
    };

    struct TrayLabels
    {
        std::wstring settings = L"Settings", about = L"About", exit = L"Exit";
    };

    class Tray
    {
    public:
        explicit Tray(HWND window);
        ~Tray();
        void Restore();
        void Replace(std::vector<TrayItem> items, std::wstring_view tooltip, TrayLabels labels = {});
        std::optional<TrayItem> Handle(WPARAM wparam, LPARAM notification);

    private:
        NOTIFYICONDATAW icon_{};
        std::vector<TrayItem> items_;
        TrayLabels labels_;
    };

    class ChildSupervisor
    {
    public:
        ChildSupervisor(std::filesystem::path application, std::filesystem::path profile);
        ~ChildSupervisor() = default;
        void Tick();
        void Recycle();
        void GrantForeground() const;
        DWORD Pid() const { return pid_.load(); }
        ULONGLONG StartedAt() const { return startedAt_; }
        void Ready();
        void Stop();

    private:
        void ScheduleRestart();
        Handle job_, process_;
        std::filesystem::path application_, profile_;
        std::atomic<DWORD> pid_ = 0;
        ULONGLONG startedAt_ = 0, nextStart_ = 0;
        unsigned failures_ = 0;
        bool ready_ = false;
    };
}
