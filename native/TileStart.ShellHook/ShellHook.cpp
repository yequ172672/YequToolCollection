// Copyright 2026 Narylr350
// SPDX-License-Identifier: Apache-2.0
// Modified for YequToolCollection. See the StartMenu NOTICE and LICENSE.TileStart.

#include <windows.h>

#include <cstdint>
#include <cstdio>
#include <cstring>

namespace
{
    enum class ShellAdapter : std::uintptr_t
    {
        None = 0,
        Win10 = 1,
        Win11Legacy = 2,
        Win11Modern = 3,
    };

    constexpr char kOpenCommand[] = "SHELL_OPEN";
    constexpr BYTE kOpenAccepted = 1;
    constexpr DWORD kPipeTimeoutMilliseconds = 75;
    constexpr wchar_t kNativeStartBypassEventName[] = L"Local\\YequToolCollection.StartMenu.NativeStart";

    HMODULE g_module = nullptr;
    HANDLE g_worker_thread = nullptr;
    HANDLE g_stop_event = nullptr;
    HANDLE g_ready_event = nullptr;
    HANDLE g_native_start_bypass_event = nullptr;
    HHOOK g_mouse_hook = nullptr;
    HHOOK g_progman_hook = nullptr;
    HWND g_start_button = nullptr;
    ShellAdapter g_adapter = ShellAdapter::None;
    LONG g_started = 0;
    LONG g_install_succeeded = 0;

    const char* AdapterName(ShellAdapter adapter)
    {
        switch (adapter)
        {
        case ShellAdapter::Win10:
            return "Win10";
        case ShellAdapter::Win11Legacy:
            return "Win11-legacy";
        case ShellAdapter::Win11Modern:
            return "Win11-modern";
        default:
            return "unknown";
        }
    }

    void WriteShellLog(const char* message)
    {
        OutputDebugStringA(message);
    }

    DWORD PipeMillisecondsRemaining(ULONGLONG deadline)
    {
        const auto now = GetTickCount64();
        return now < deadline ? static_cast<DWORD>(deadline - now) : 0;
    }

    bool CompletePipeTransfer(HANDLE pipe, OVERLAPPED& operation, BOOL started,
                              DWORD expected_size, ULONGLONG deadline)
    {
        DWORD transferred = 0;
        if (started)
        {
            return GetOverlappedResult(pipe, &operation, &transferred, FALSE) && transferred == expected_size;
        }
        if (GetLastError() != ERROR_IO_PENDING)
        {
            return false;
        }
        if (GetOverlappedResultEx(pipe, &operation, &transferred, PipeMillisecondsRemaining(deadline), FALSE))
        {
            return transferred == expected_size;
        }

        const DWORD error = GetLastError();
        if (error != WAIT_TIMEOUT && error != ERROR_IO_INCOMPLETE)
        {
            return false;
        }

        CancelIoEx(pipe, &operation);
        // Reap the canceled local pipe I/O before its buffer and OVERLAPPED leave the stack.
        // If completion won the cancellation race, report the actual transfer result.
        return GetOverlappedResult(pipe, &operation, &transferred, TRUE) && transferred == expected_size;
    }

    BOOL RequestHostOpen()
    {
        const auto deadline = GetTickCount64() + kPipeTimeoutMilliseconds;
        DWORD session = 0;
        if (!ProcessIdToSessionId(GetCurrentProcessId(), &session))
            return FALSE;

        wchar_t pipe_name[128]{};
        swprintf_s(pipe_name, L"\\\\.\\pipe\\YequToolCollection.StartMenu.%lu", session);
        const DWORD connect_budget = PipeMillisecondsRemaining(deadline);
        if (connect_budget == 0 || !WaitNamedPipeW(pipe_name, connect_budget))
        {
            return FALSE;
        }

        const HANDLE pipe = CreateFileW(pipe_name,
                                        GENERIC_READ | GENERIC_WRITE,
                                        0,
                                        nullptr,
                                        OPEN_EXISTING,
                                        FILE_FLAG_OVERLAPPED,
                                        nullptr);
        if (pipe == INVALID_HANDLE_VALUE)
        {
            return FALSE;
        }

        const HANDLE completed = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (completed == nullptr)
        {
            CloseHandle(pipe);
            return FALSE;
        }

        ULONG server_process = 0;
        if (GetNamedPipeServerProcessId(pipe, &server_process) && server_process != 0)
        {
            AllowSetForegroundWindow(server_process);
        }

        BYTE response = 0;
        OVERLAPPED write_request{};
        OVERLAPPED read_response{};
        OVERLAPPED confirm_request{};
        write_request.hEvent = read_response.hEvent = confirm_request.hEvent = completed;
        const DWORD request_size = sizeof(kOpenCommand) - 1;
        const bool delivered = PipeMillisecondsRemaining(deadline) != 0
            && CompletePipeTransfer(pipe, write_request,
                                    WriteFile(pipe, kOpenCommand, request_size, nullptr, &write_request),
                                    request_size, deadline)
            && CompletePipeTransfer(pipe, read_response,
                                    ReadFile(pipe, &response, sizeof(response), nullptr, &read_response),
                                    sizeof(response), deadline)
            && response == kOpenAccepted
            && PipeMillisecondsRemaining(deadline) != 0
            && CompletePipeTransfer(pipe, confirm_request,
                                    WriteFile(pipe, &kOpenAccepted, sizeof(kOpenAccepted), nullptr, &confirm_request),
                                    sizeof(kOpenAccepted), deadline);
        CloseHandle(completed);
        CloseHandle(pipe);
        return delivered;
    }

    HWND FindWin10StartButton(HWND taskbar)
    {
        return FindWindowExW(taskbar, nullptr, L"Start", nullptr);
    }

    HWND FindWin11StartButton(HWND taskbar)
    {
        return FindWindowExW(taskbar, nullptr, L"Start", nullptr);
    }

    void RefreshStartButton()
    {
        const HWND taskbar = FindWindowW(L"Shell_TrayWnd", nullptr);
        if (taskbar == nullptr)
        {
            g_start_button = nullptr;
            return;
        }

        switch (g_adapter)
        {
        case ShellAdapter::Win10:
            g_start_button = FindWin10StartButton(taskbar);
            break;
        case ShellAdapter::Win11Legacy:
        case ShellAdapter::Win11Modern:
            g_start_button = FindWin11StartButton(taskbar);
            break;
        default:
            g_start_button = nullptr;
            break;
        }
    }

    bool IsStartButtonHit(HWND start_button, POINT point)
    {
        RECT bounds{};
        if (!GetWindowRect(start_button, &bounds) || !PtInRect(&bounds, point))
        {
            return false;
        }

        // Win11 may render the button in the taskbar while its Start HWND is hidden.
        const HWND taskbar = GetAncestor(start_button, GA_ROOT);
        const HWND hit_window = WindowFromPoint(point);
        return taskbar != nullptr && hit_window != nullptr && GetAncestor(hit_window, GA_ROOT) == taskbar;
    }

    LRESULT CALLBACK MouseHook(int code, WPARAM message, LPARAM data)
    {
        if (code == HC_ACTION && message == WM_LBUTTONDOWN && g_start_button != nullptr)
        {
            const auto* mouse = reinterpret_cast<const MSLLHOOKSTRUCT*>(data);
            if (IsStartButtonHit(g_start_button, mouse->pt) && RequestHostOpen())
            {
                return 1;
            }
        }

        return CallNextHookEx(g_mouse_hook, code, message, data);
    }

    LRESULT CALLBACK ProgmanMessageHook(int code, WPARAM remove_message, LPARAM data)
    {
        if (code == HC_ACTION && remove_message == PM_REMOVE && data != 0)
        {
            auto* message = reinterpret_cast<MSG*>(data);
            if (message->message == WM_SYSCOMMAND && (message->wParam & 0xFFF0) == SC_TASKLIST)
            {
                if (g_native_start_bypass_event != nullptr &&
                    WaitForSingleObject(g_native_start_bypass_event, 0) == WAIT_OBJECT_0)
                {
                    WriteShellLog("SC_TASKLIST bypassed for an explicit native Start-menu request.");
                    return CallNextHookEx(g_progman_hook, code, remove_message, data);
                }

                const BOOL delivered = RequestHostOpen();
                char diagnostic[160]{};
                sprintf_s(diagnostic,
                          "SC_TASKLIST observed: remove=%llu, hwnd=0x%p, lParam=0x%llX, delivered=%d.",
                          static_cast<unsigned long long>(remove_message),
                          message->hwnd,
                          static_cast<unsigned long long>(message->lParam),
                          delivered);
                WriteShellLog(diagnostic);
                if (delivered)
                {
                    message->message = WM_NULL;
                }
            }
        }

        return CallNextHookEx(g_progman_hook, code, remove_message, data);
    }

    DWORD WINAPI WorkerThread(LPVOID)
    {
        MSG message{};
        PeekMessageW(&message, nullptr, WM_USER, WM_USER, PM_NOREMOVE);
        // 一次注入的 Win 键可能连续投递多条 SC_TASKLIST；旁路必须保持到 Host 主动 Reset，
        // 否则自动复位只放过第一条，紧随其后的消息仍会重新打开 TileStart。
        g_native_start_bypass_event = CreateEventW(nullptr, TRUE, FALSE, kNativeStartBypassEventName);
        RefreshStartButton();
        g_mouse_hook = SetWindowsHookExW(WH_MOUSE_LL, MouseHook, g_module, 0);
        const HWND progman = FindWindowW(L"Progman", nullptr);
        const DWORD progman_thread = progman == nullptr ? 0 : GetWindowThreadProcessId(progman, nullptr);
        g_progman_hook = progman_thread == 0
                            ? nullptr
                            : SetWindowsHookExW(WH_GETMESSAGE, ProgmanMessageHook, g_module, progman_thread);
        WriteShellLog(g_progman_hook == nullptr
                          ? "Progman SC_TASKLIST interception installation failed."
                          : "Progman SC_TASKLIST interception installed.");
        if (g_mouse_hook != nullptr && g_start_button != nullptr)
        {
            InterlockedExchange(&g_install_succeeded, 1);
        }
        SetEvent(g_ready_event);

        const HANDLE stop_handle[] = {g_stop_event};
        while (MsgWaitForMultipleObjects(1, stop_handle, FALSE, 250, QS_ALLINPUT) != WAIT_OBJECT_0)
        {
            while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE))
            {
                TranslateMessage(&message);
                DispatchMessageW(&message);
            }

            RefreshStartButton();
        }

        if (g_mouse_hook != nullptr)
        {
            UnhookWindowsHookEx(g_mouse_hook);
            g_mouse_hook = nullptr;
        }

        if (g_progman_hook != nullptr)
        {
            UnhookWindowsHookEx(g_progman_hook);
            g_progman_hook = nullptr;
        }

        return 0;
    }
} // namespace

extern "C" __declspec(dllexport) DWORD WINAPI TileStartInstallHook(LPVOID parameter)
{
    const auto adapter = static_cast<ShellAdapter>(reinterpret_cast<std::uintptr_t>(parameter));
    if (adapter != ShellAdapter::Win10 && adapter != ShellAdapter::Win11Legacy &&
        adapter != ShellAdapter::Win11Modern)
    {
        return FALSE;
    }

    char adapter_diagnostic[96]{};
    sprintf_s(adapter_diagnostic, "Installing Shell hooks with adapter=%s.", AdapterName(adapter));
    WriteShellLog(adapter_diagnostic);

    if (InterlockedCompareExchange(&g_started, 1, 0) != 0)
    {
        return g_adapter == adapter && InterlockedCompareExchange(&g_install_succeeded, 0, 0) != 0;
    }

    g_adapter = adapter;

    g_stop_event = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    g_ready_event = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (g_stop_event == nullptr || g_ready_event == nullptr)
    {
        if (g_stop_event != nullptr) CloseHandle(g_stop_event);
        if (g_ready_event != nullptr) CloseHandle(g_ready_event);
        g_stop_event = g_ready_event = nullptr;
        InterlockedExchange(&g_started, 0);
        return FALSE;
    }

    g_worker_thread = CreateThread(nullptr, 0, WorkerThread, nullptr, 0, nullptr);
    if (g_worker_thread == nullptr || WaitForSingleObject(g_ready_event, 1000) != WAIT_OBJECT_0)
    {
        return FALSE;
    }

    return InterlockedCompareExchange(&g_install_succeeded, 0, 0) != 0;
}

extern "C" __declspec(dllexport) DWORD WINAPI TileStartStopHook(LPVOID)
{
    if (InterlockedCompareExchange(&g_started, 0, 0) == 0)
    {
        return TRUE;
    }

    SetEvent(g_stop_event);
    if (g_worker_thread != nullptr && WaitForSingleObject(g_worker_thread, 1500) != WAIT_OBJECT_0)
        return FALSE;
    if (g_worker_thread != nullptr)
    {
        CloseHandle(g_worker_thread);
        g_worker_thread = nullptr;
    }
    if (g_stop_event != nullptr)
    {
        CloseHandle(g_stop_event);
        g_stop_event = nullptr;
    }
    if (g_ready_event != nullptr)
    {
        CloseHandle(g_ready_event);
        g_ready_event = nullptr;
    }
    if (g_native_start_bypass_event != nullptr)
    {
        CloseHandle(g_native_start_bypass_event);
        g_native_start_bypass_event = nullptr;
    }

    g_start_button = nullptr;
    g_adapter = ShellAdapter::None;
    g_install_succeeded = 0;
    g_started = 0;
    return TRUE;
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_module = module;
        DisableThreadLibraryCalls(module);
    }

    return TRUE;
}
