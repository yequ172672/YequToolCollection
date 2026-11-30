#include "Runner.h"
#include <sddl.h>
#include <shlobj.h>
#include <system_error>

namespace yequ
{
    [[noreturn]] void Win32Error(const char* operation, DWORD error)
    {
        throw std::system_error(static_cast<int>(error), std::system_category(), operation);
    }

    std::wstring UserSid(DWORD pid)
    {
        Handle process;
        HANDLE source = GetCurrentProcess();
        if (pid != GetCurrentProcessId())
        {
            process.reset(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid));
            if (!process) Win32Error("OpenProcess");
            source = process.get();
        }

        HANDLE raw = nullptr;
        if (!OpenProcessToken(source, TOKEN_QUERY, &raw)) Win32Error("OpenProcessToken");
        Handle token(raw);
        DWORD size = 0;
        GetTokenInformation(token.get(), TokenUser, nullptr, 0, &size);
        std::vector<BYTE> data(size);
        if (!GetTokenInformation(token.get(), TokenUser, data.data(), size, &size))
            Win32Error("GetTokenInformation");
        LPWSTR sid = nullptr;
        if (!ConvertSidToStringSidW(reinterpret_cast<TOKEN_USER*>(data.data())->User.Sid, &sid))
            Win32Error("ConvertSidToStringSid");
        std::unique_ptr<wchar_t, decltype(&LocalFree)> owned(sid, LocalFree);
        return owned.get();
    }

    std::wstring PipePath(std::wstring_view name)
    {
        return L"\\\\.\\pipe\\" + std::wstring(name);
    }

    std::wstring ExecutablePath()
    {
        std::wstring path(32768, L'\0');
        const DWORD size = GetModuleFileNameW(nullptr, path.data(), static_cast<DWORD>(path.size()));
        if (!size || size == path.size()) Win32Error("GetModuleFileName");
        path.resize(size);
        return path;
    }

    std::wstring Quote(std::wstring_view argument)
    {
        std::wstring quoted = L"\"";
        size_t slashes = 0;
        for (wchar_t ch : argument)
        {
            if (ch == L'\\') { ++slashes; continue; }
            quoted.append(ch == L'"' ? slashes * 2 + 1 : slashes, L'\\');
            slashes = 0;
            quoted.push_back(ch);
        }
        quoted.append(slashes * 2, L'\\');
        return quoted + L'"';
    }

    LaunchOptions LaunchOptions::Parse(int count, wchar_t* const* args)
    {
        LaunchOptions options;
        PWSTR raw = nullptr;
        if (FAILED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &raw)))
            throw std::runtime_error("Could not resolve LocalAppData.");
        std::unique_ptr<wchar_t, decltype(&CoTaskMemFree)> local(raw, CoTaskMemFree);
        options.profile = std::filesystem::path(local.get()) / L"YequToolCollection";
        options.arguments.assign(args + 1, args + count);

        const auto executable = std::filesystem::path(ExecutablePath());
        const bool uninstaller = _wcsicmp(executable.filename().c_str(), L"Uninstall.exe") == 0;
        bool noInstall = false, explicitProfile = false, install = false, update = false, uninstall = uninstaller;
        if (uninstaller) options.arguments.push_back(L"--uninstall");
        for (int index = 1; index < count; ++index)
        {
            std::wstring_view arg(args[index]);
            const auto value = [&]() -> std::wstring
            {
                if (index + 1 == count || std::wstring_view(args[index + 1]).starts_with(L"--"))
                    throw std::invalid_argument("Missing launch argument value.");
                return args[++index];
            };
            if (arg == L"--profile") { options.profile = std::filesystem::absolute(value()).lexically_normal(); explicitProfile = true; }
            else if (arg == L"--install-dir") { (void)value(); }
            else if (arg == L"--no-install") noInstall = true;
            else if (arg == L"--install") install = true;
            else if (arg == L"--update") update = true;
            else if (arg == L"--uninstall") uninstall = true;
            else if (arg == L"--purge-profile") { /* Managed installer validates and removes the profile. */ }
            else if (arg == L"--quiet") options.quiet = true;
            else if (arg == L"--background") options.background = true;
            else if (arg == L"--shutdown") options.activation = { L"Shutdown", {}, {} };
            else if (arg == L"--settings") options.activation = {};
            else if (arg == L"--about") options.activation = { L"OpenSettings", {}, L"about" };
            else if (arg == L"--activate") options.activation = { L"ActivateModule", value(), value() };
            else throw std::invalid_argument("Unknown launch argument.");
        }

        if (uninstall && (install || update))
            throw std::invalid_argument("--uninstall cannot be combined with --install or --update.");
        const auto directory = executable.parent_path();
        const bool packaged = std::filesystem::is_regular_file(directory / L"Uninstall.exe");
        options.maintenance = uninstall || install || update ||
            (packaged && !explicitProfile && !noInstall && options.activation.kind != L"Shutdown");
        return options;
    }

    Instance::Instance()
    {
        sid = UserSid();
        if (!ProcessIdToSessionId(GetCurrentProcessId(), &session)) Win32Error("ProcessIdToSessionId");
        name = L"YequToolCollection." + sid + L"." + std::to_wstring(session);
        mutex.reset(CreateMutexW(nullptr, FALSE, (L"Local\\" + name).c_str()));
        if (!mutex) Win32Error("CreateMutex");
        const DWORD result = WaitForSingleObject(mutex.get(), 0);
        if (result == WAIT_FAILED) Win32Error("WaitForSingleObject");
        primary = result == WAIT_OBJECT_0 || result == WAIT_ABANDONED;
    }

    Instance::~Instance()
    {
        if (primary) ReleaseMutex(mutex.get());
    }

    int RunMaintenance(const LaunchOptions& options, const std::filesystem::path& legacyHost)
    {
        std::wstring command = Quote(legacyHost.native()) + L" --runner-maintenance";
        for (const auto& arg : options.arguments) command += L" " + Quote(arg);
        STARTUPINFOW info{};
        info.cb = sizeof(info);
        PROCESS_INFORMATION process{};
        if (!CreateProcessW(legacyHost.c_str(), command.data(), nullptr, nullptr, FALSE, 0, nullptr,
            legacyHost.parent_path().c_str(), &info, &process))
            Win32Error("Launch managed installer");
        Handle child(process.hProcess), thread(process.hThread);
        AllowSetForegroundWindow(process.dwProcessId);
        if (WaitForSingleObject(child.get(), INFINITE) != WAIT_OBJECT_0) Win32Error("Wait for managed installer");
        DWORD result = 1;
        if (!GetExitCodeProcess(child.get(), &result)) Win32Error("GetExitCodeProcess");
        return static_cast<int>(result);
    }
}
