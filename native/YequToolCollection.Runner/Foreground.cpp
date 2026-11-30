#include "MouseGesture.h"

namespace yequ
{
    Foreground* Foreground::active_ = nullptr;

    Foreground::Foreground(std::function<bool(DWORD)> isChild) : isChild_(std::move(isChild))
    {
        hook_ = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, nullptr, OnEvent,
            0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        if (!hook_) Win32Error("SetWinEventHook");
        active_ = this;
        Observe(GetForegroundWindow());
    }

    Foreground::~Foreground()
    {
        active_ = nullptr;
        UnhookWinEvent(hook_);
    }

    void CALLBACK Foreground::OnEvent(HWINEVENTHOOK, DWORD, HWND hwnd, LONG, LONG, DWORD, DWORD)
    {
        if (active_) active_->Observe(hwnd);
    }

    std::optional<Target> Foreground::ExternalTarget(HWND hwnd) const
    {
        DWORD pid = 0;
        if (!hwnd || !GetWindowThreadProcessId(hwnd, &pid) || pid == GetCurrentProcessId() || isChild_(pid) ||
            hwnd == GetDesktopWindow() || hwnd == GetShellWindow()) return std::nullopt;
        // Tray activation passes through Explorer's taskbar/menu. Keep the external editor.
        wchar_t name[128]{};
        GetClassNameW(hwnd, name, static_cast<int>(std::size(name)));
        for (const auto shell : { L"Shell_TrayWnd", L"Shell_SecondaryTrayWnd", L"NotifyIconOverflowWindow",
            L"TrayNotifyWnd", L"ReBarWindow32", L"MSTaskSwWClass", L"Button", L"TaskSwitcherWnd",
            L"MultitaskingViewFrame", L"ImmersiveLauncher", L"ShellExperienceHost", L"WorkerW", L"#32768" })
            if (_wcsicmp(name, shell) == 0) return std::nullopt;
        return Target{ hwnd, pid };
    }

    std::optional<Target> Foreground::CurrentExternal() const
    {
        return ExternalTarget(GetForegroundWindow());
    }

    void Foreground::Observe(HWND hwnd)
    {
        if (const auto target = ExternalTarget(hwnd)) last_ = target;
    }

    std::optional<Target> Foreground::Freeze()
    {
        Observe(GetForegroundWindow());
        return last_ && IsValid(*last_) ? last_ : std::nullopt;
    }

    bool MouseHoldSettings::Allows(bool fullscreen, std::wstring_view process) const
    {
        if (fullscreen && excludeFullscreen) return false;
        if (excludedProcesses.empty()) return true;
        if (process.empty()) return false;
        return std::ranges::none_of(excludedProcesses, [&](const auto& excluded)
        {
            return CompareStringOrdinal(process.data(), static_cast<int>(process.size()),
                excluded.data(), static_cast<int>(excluded.size()), TRUE) == CSTR_EQUAL;
        });
    }

    std::optional<Target> Foreground::MouseTarget(HWND hwnd, const MouseHoldSettings& settings) const
    {
        DWORD pid = 0;
        if (!hwnd || hwnd == GetDesktopWindow() || hwnd == GetShellWindow() || !IsWindowVisible(hwnd) ||
            IsIconic(hwnd) || !GetWindowThreadProcessId(hwnd, &pid) || pid == GetCurrentProcessId() || isChild_(pid))
            return std::nullopt;

        bool fullscreen = false;
        if (settings.excludeFullscreen)
        {
            RECT rect{};
            MONITORINFO monitor{};
            monitor.cbSize = sizeof(monitor);
            if (!GetWindowRect(hwnd, &rect) ||
                !GetMonitorInfoW(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), &monitor))
                return std::nullopt;
            const auto& bounds = monitor.rcMonitor;
            fullscreen = rect.left <= bounds.left && rect.top <= bounds.top &&
                rect.right >= bounds.right && rect.bottom >= bounds.bottom;
        }

        std::wstring_view processName;
        std::wstring path;
        if (!fullscreen && !settings.excludedProcesses.empty())
        {
            const Handle process(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid));
            if (!process) return std::nullopt;
            path.resize(32768);
            auto length = static_cast<DWORD>(path.size());
            if (!QueryFullProcessImageNameW(process.get(), 0, path.data(), &length)) return std::nullopt;
            path.resize(length);
            processName = std::wstring_view(path).substr(path.find_last_of(L"\\/") + 1);
        }
        const Target target{ hwnd, pid };
        return settings.Allows(fullscreen, processName) && IsValid(target) ? std::optional(target) : std::nullopt;
    }

    bool Foreground::IsValid(Target target) const
    {
        DWORD pid = 0;
        return target.hwnd && IsWindow(target.hwnd) && GetWindowThreadProcessId(target.hwnd, &pid) &&
            pid == target.pid && pid != GetCurrentProcessId() && !isChild_(pid);
    }
}
