// Copyright 2026 Narylr350
// SPDX-License-Identifier: Apache-2.0
// Modified for YequToolCollection. See the StartMenu NOTICE and LICENSE.TileStart.

#include <windows.h>
#include <tlhelp32.h>

#include <filesystem>
#include <format>
#include <iostream>
#include <optional>
#include <string>
#include <string_view>

namespace
{
    enum class ShellAdapter : std::uintptr_t
    {
        Win10 = 1,
        Win11Legacy = 2,
        Win11Modern = 3,
    };

    ShellAdapter GetShellAdapter(DWORD build)
    {
        if (build < 22000)
        {
            return ShellAdapter::Win10;
        }

        return build < 26100 ? ShellAdapter::Win11Legacy : ShellAdapter::Win11Modern;
    }

    bool IsValidatedBuild(DWORD build)
    {
        return build == 19045 || build == 22631 || build == 26200;
    }

    std::wstring_view AdapterName(ShellAdapter adapter)
    {
        switch (adapter)
        {
        case ShellAdapter::Win10:
            return L"Win10";
        case ShellAdapter::Win11Legacy:
            return L"Win11-legacy";
        case ShellAdapter::Win11Modern:
            return L"Win11-modern";
        }

        return L"unknown";
    }

    ShellAdapter SelectShellAdapter(const std::optional<DWORD> build)
    {
        const auto adapter = GetShellAdapter(build.value_or(26100));
        if (build)
        {
            std::wcout << std::format(L"Windows build {} selected the {} adapter ({}).\n",
                                      *build,
                                      AdapterName(adapter),
                                      IsValidatedBuild(*build) ? L"validated build" : L"compatibility fallback")
                       << std::flush;
        }
        else
        {
            std::wcout << std::format(
                L"Windows build detection was unavailable; selected the {} adapter as a compatibility fallback.\n",
                AdapterName(adapter))
                       << std::flush;
        }

        return adapter;
    }

    std::optional<DWORD> GetWindowsBuildNumber()
    {
        const HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
        const auto rtl_get_version = reinterpret_cast<LONG(WINAPI*)(OSVERSIONINFOW*)>(GetProcAddress(
            ntdll, "RtlGetVersion"));
        if (rtl_get_version == nullptr)
        {
            return std::nullopt;
        }

        OSVERSIONINFOW version{.dwOSVersionInfoSize = sizeof(version)};
        return rtl_get_version(&version) == 0 ? std::optional{version.dwBuildNumber} : std::nullopt;
    }

    std::optional<DWORD> FindShellExplorerProcessId()
    {
        const HWND shell = GetShellWindow();
        DWORD process_id = 0;
        if (shell != nullptr)
        {
            GetWindowThreadProcessId(shell, &process_id);
        }

        if (process_id == 0)
            return std::nullopt;
        const HANDLE process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, process_id);
        if (process == nullptr)
            return std::nullopt;

        wchar_t image[MAX_PATH]{};
        DWORD image_length = MAX_PATH;
        wchar_t windows[MAX_PATH]{};
        const UINT windows_length = GetWindowsDirectoryW(windows, MAX_PATH);
        const bool found = QueryFullProcessImageNameW(process, 0, image, &image_length) != FALSE;
        CloseHandle(process);
        if (!found || windows_length == 0 || windows_length >= MAX_PATH)
            return std::nullopt;

        const auto expected = std::filesystem::path(windows) / L"explorer.exe";
        return _wcsicmp(expected.c_str(), image) == 0 ? std::optional{process_id} : std::nullopt;
    }

    std::optional<std::uintptr_t> FindRemoteModuleBase(DWORD process_id, const std::wstring& dll_path)
    {
        const HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, process_id);
        if (snapshot == INVALID_HANDLE_VALUE)
        {
            return std::nullopt;
        }

        MODULEENTRY32W module{.dwSize = sizeof(module)};
        if (!Module32FirstW(snapshot, &module))
        {
            CloseHandle(snapshot);
            return std::nullopt;
        }

        do
        {
            if (_wcsicmp(module.szExePath, dll_path.c_str()) == 0)
            {
                CloseHandle(snapshot);
                return reinterpret_cast<std::uintptr_t>(module.modBaseAddr);
            }
        }
        while (Module32NextW(snapshot, &module));

        CloseHandle(snapshot);
        return std::nullopt;
    }

    std::optional<std::uintptr_t> FindRemoteExport(DWORD process_id, const std::wstring& dll_path,
                                                   const char* export_name)
    {
        const HMODULE local_module = LoadLibraryW(dll_path.c_str());
        if (local_module == nullptr)
        {
            return std::nullopt;
        }

        const auto local_export = reinterpret_cast<std::uintptr_t>(GetProcAddress(local_module, export_name));
        const auto local_base = reinterpret_cast<std::uintptr_t>(local_module);
        const auto remote_base = FindRemoteModuleBase(process_id, dll_path);
        FreeLibrary(local_module);
        if (local_export == 0 || !remote_base)
        {
            return std::nullopt;
        }

        return *remote_base + (local_export - local_base);
    }

    std::optional<DWORD> CallRemoteExport(HANDLE process, std::uintptr_t address, LPVOID parameter = nullptr)
    {
        const HANDLE thread = CreateRemoteThread(process,
                                                 nullptr,
                                                 0,
                                                 reinterpret_cast<LPTHREAD_START_ROUTINE>(address),
                                                 parameter,
                                                 0,
                                                 nullptr);
        if (thread == nullptr)
        {
            return std::nullopt;
        }

        const DWORD wait = WaitForSingleObject(thread, 3000);
        DWORD result = 0;
        GetExitCodeThread(thread, &result);
        CloseHandle(thread);
        return wait == WAIT_OBJECT_0 ? std::optional{result} : std::nullopt;
    }

    bool LoadRemoteLibrary(HANDLE process, const std::wstring& dll_path)
    {
        const SIZE_T byte_count = (dll_path.size() + 1) * sizeof(wchar_t);
        const LPVOID remote_path = VirtualAllocEx(process, nullptr, byte_count, MEM_COMMIT | MEM_RESERVE,
                                                  PAGE_READWRITE);
        if (remote_path == nullptr)
        {
            return false;
        }

        SIZE_T written = 0;
        const BOOL copied = WriteProcessMemory(process, remote_path, dll_path.c_str(), byte_count, &written);
        const HMODULE kernel32 = GetModuleHandleW(L"kernel32.dll");
        const auto load_library = reinterpret_cast<LPTHREAD_START_ROUTINE>(GetProcAddress(kernel32, "LoadLibraryW"));
        const auto result = copied && written == byte_count
                                ? CallRemoteExport(process, reinterpret_cast<std::uintptr_t>(load_library), remote_path)
                                : std::nullopt;
        VirtualFreeEx(process, remote_path, 0, MEM_RELEASE);
        return result && *result != 0;
    }

    int InjectWithAdapter(const std::filesystem::path& dll_path, DWORD process_id, ShellAdapter adapter)
    {
        const std::wstring absolute_path = std::filesystem::absolute(dll_path).wstring();
        const HANDLE process = OpenProcess(
            PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION | PROCESS_VM_READ |
            PROCESS_VM_WRITE,
            FALSE,
            process_id);
        if (process == nullptr)
        {
            std::wcerr << std::format(L"Unable to open process {}: error={}\n", process_id, GetLastError());
            return 1;
        }

        if (!FindRemoteModuleBase(process_id, absolute_path) && !LoadRemoteLibrary(process, absolute_path))
        {
            std::wcerr << std::format(L"Remote LoadLibraryW failed: error={}\n", GetLastError());
            CloseHandle(process);
            return 1;
        }

        const auto install_export = FindRemoteExport(process_id, absolute_path, "TileStartInstallHook");
        const auto adapter_parameter = reinterpret_cast<LPVOID>(static_cast<std::uintptr_t>(adapter));
        const auto result = install_export
                                ? CallRemoteExport(process, *install_export, adapter_parameter)
                                : std::nullopt;
        CloseHandle(process);
        if (!result || *result == 0)
        {
            std::wcerr << L"ShellHook loaded but could not install its Explorer hooks.\n";
            return 1;
        }

        std::wcout << std::format(L"Injected and started '{}' in PID {} using the {} adapter.\n",
                                  absolute_path,
                                  process_id,
                                  AdapterName(adapter))
                   << std::flush;
        return 0;
    }

    int Stop(const std::filesystem::path& dll_path, DWORD process_id)
    {
        const std::wstring absolute_path = std::filesystem::absolute(dll_path).wstring();
        const HANDLE process = OpenProcess(
            PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION | PROCESS_VM_READ,
            FALSE,
            process_id);
        if (process == nullptr)
        {
            std::wcerr << std::format(L"Unable to open process {}: error={}\n", process_id, GetLastError());
            return 1;
        }

        const auto remote_module = FindRemoteModuleBase(process_id, absolute_path);
        const auto stop_export = FindRemoteExport(process_id, absolute_path, "TileStartStopHook");
        const auto stopped = stop_export ? CallRemoteExport(process, *stop_export) : std::nullopt;
        if (!remote_module || !stopped || *stopped == 0)
        {
            CloseHandle(process);
            std::wcerr << L"ShellHook was not running or could not be stopped.\n";
            return 1;
        }

        const HMODULE kernel32 = GetModuleHandleW(L"kernel32.dll");
        const auto free_library = reinterpret_cast<std::uintptr_t>(GetProcAddress(kernel32, "FreeLibrary"));
        const auto unloaded = CallRemoteExport(process, free_library, reinterpret_cast<LPVOID>(*remote_module));
        CloseHandle(process);
        if (!unloaded || *unloaded == 0)
        {
            std::wcerr << L"ShellHook stopped but could not be unloaded.\n";
            return 1;
        }

        std::wcout << std::format(L"Stopped and unloaded ShellHook in PID {}.\n", process_id);
        return 0;
    }

    int Watch(const std::filesystem::path& dll_path, DWORD host_process_id, const wchar_t* stop_event_name)
    {
        const auto build = GetWindowsBuildNumber();
        const auto adapter = SelectShellAdapter(build);

        const HANDLE host_process = OpenProcess(SYNCHRONIZE, FALSE, host_process_id);
        const HANDLE stop_event = OpenEventW(SYNCHRONIZE, FALSE, stop_event_name);
        if (host_process == nullptr || stop_event == nullptr)
        {
            if (host_process != nullptr)
            {
                CloseHandle(host_process);
            }
            if (stop_event != nullptr)
            {
                CloseHandle(stop_event);
            }
            std::wcerr << std::format(L"Unable to monitor Host process {}: error={}\n", host_process_id,
                                      GetLastError());
            return 1;
        }

        const HANDLE wait_handles[] = {host_process, stop_event};
        DWORD injected_process_id = 0;
        DWORD attempted_process_id = 0;
        while (WaitForMultipleObjects(2, wait_handles, FALSE, 500) == WAIT_TIMEOUT)
        {
            const auto shell_process_id = FindShellExplorerProcessId();
            if (!shell_process_id)
            {
                injected_process_id = 0;
            }
            else if (*shell_process_id != injected_process_id)
            {
                attempted_process_id = *shell_process_id;
                if (InjectWithAdapter(dll_path, *shell_process_id, adapter) == 0)
                    injected_process_id = *shell_process_id;
            }
        }

        CloseHandle(stop_event);
        CloseHandle(host_process);
        const auto shell_process_id = FindShellExplorerProcessId();
        if (shell_process_id && *shell_process_id == attempted_process_id &&
            FindRemoteModuleBase(*shell_process_id, dll_path.wstring()))
        {
            for (int attempt = 0; attempt < 3 && Stop(dll_path, *shell_process_id) != 0; ++attempt)
            {
                Sleep(250);
            }
        }

        return 0;
    }

    std::optional<DWORD> ParseProcessId(const wchar_t* value)
    {
        try
        {
            std::size_t parsed = 0;
            const auto pid = std::stoul(value, &parsed);
            return parsed == std::wstring_view(value).size() ? std::optional<DWORD>{pid} : std::nullopt;
        }
        catch (...)
        {
            return std::nullopt;
        }
    }
} // namespace

// The watcher accepts only the host PID. The hook DLL must sit beside this executable.
int wmain(int argc, wchar_t* argv[])
{
    if (argc != 3 || std::wstring_view(argv[1]) != L"--watch")
    {
        std::wcerr << L"Usage: TileStart.Injector.exe --watch <host-pid>\n";
        return 2;
    }

    const auto host_process_id = ParseProcessId(argv[2]);
    if (!host_process_id || *host_process_id == 0)
        return 2;

    wchar_t executable[MAX_PATH]{};
    const auto length = GetModuleFileNameW(nullptr, executable, MAX_PATH);
    if (length == 0 || length == MAX_PATH)
        return 1;

    const auto dll_path = std::filesystem::path(executable).parent_path() / L"TileStart.ShellHook.dll";
    if (!std::filesystem::is_regular_file(dll_path))
        return 1;

    const auto stop_event = std::format(L"Local\\YequToolCollection.StartMenu.Stop.{}", *host_process_id);
    return Watch(dll_path, *host_process_id, stop_event.c_str());
}
