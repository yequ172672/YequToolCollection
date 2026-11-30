#include "Ipc.h"
#include <array>

namespace yequ
{
    namespace
    {
        constexpr size_t Limit = 8192;

        bool Valid(const Activation& request)
        {
            const auto text = [](const std::wstring& value)
            {
                return !value.empty() && value.find(L'\0') == std::wstring::npos &&
                    value.find_first_not_of(L" \t\r\n") != std::wstring::npos;
            };
            return request.kind == L"OpenSettings" || request.kind == L"Shutdown" ||
                (request.kind == L"ActivateModule" && text(request.module) && text(request.command));
        }

        std::wstring OptionalString(const Json& body, std::wstring_view key)
        {
            const auto value = body.GetNamedValue(key, nullptr);
            return !value || value.ValueType() == json::JsonValueType::Null ? L"" : std::wstring(value.GetString());
        }
    }

    std::unique_ptr<PipeServer> StartLegacyActivation(const PipeIdentity& instance, QueueActivation queue)
    {
        return std::make_unique<PipeServer>(instance, instance.name, true, false,
            [queue = std::move(queue)](HANDLE pipe, HANDLE stop, DWORD)
        {
            const PipeIo io(pipe, stop, GetTickCount64() + 2000);
            std::array<char, Limit> bytes{};
            DWORD count;
            if (!io.ReadMessage(bytes, count)) return;
            Activation request;
            try
            {
                const auto body = ParseJson({ bytes.data(), count });
                request = { Field(body, L"Kind"), OptionalString(body, L"ModuleId"), OptionalString(body, L"Command") };
            }
            catch (...) { request.kind.clear(); }
            const bool accepted = Valid(request);
            if (!io.WriteMessage(accepted ? std::string_view("\1", 1) : std::string_view("\0", 1))) return;
            // Wait for the client's close before dispatch. Shutdown must not discard the buffered ACK.
            io.ReadMessage(std::span(bytes).first(1), count);
            if (accepted) queue(std::move(request));
        });
    }

    bool ForwardActivation(const Instance& instance, const Activation& activation)
    {
        const auto path = PipePath(instance.name);
        const auto deadline = GetTickCount64() + 2000;
        Handle pipe;
        do
        {
            pipe.reset(CreateFileW(path.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr));
            if (pipe) break;
            const DWORD error = GetLastError();
            if (error == ERROR_FILE_NOT_FOUND) Sleep(25);
            else if (error != ERROR_PIPE_BUSY || !WaitNamedPipeW(path.c_str(), 25))
            {
                if (error != ERROR_PIPE_BUSY) return false;
            }
        } while (GetTickCount64() < deadline);
        if (!pipe) return false;

        ULONG serverPid = 0, serverSession = 0;
        try
        {
            if (!GetNamedPipeServerProcessId(pipe.get(), &serverPid) || !GetNamedPipeServerSessionId(pipe.get(), &serverSession) ||
                serverSession != instance.session || UserSid(serverPid) != instance.sid) return false;
        }
        catch (const std::system_error&) { return false; }

        AllowSetForegroundWindow(serverPid);
        DWORD mode = PIPE_READMODE_MESSAGE;
        if (!SetNamedPipeHandleState(pipe.get(), &mode, nullptr, nullptr)) return false;
        Json json;
        Set(json, L"Kind", activation.kind);
        if (!activation.module.empty()) Set(json, L"ModuleId", activation.module);
        if (!activation.command.empty()) Set(json, L"Command", activation.command);
        const auto body = Utf8(json.Stringify());
        if (body.size() > Limit) return false;
        const PipeIo io(pipe.get(), nullptr, deadline);
        std::array<char, 1> reply{};
        DWORD count;
        return io.WriteMessage(body) && io.ReadMessage(reply, count) && count == 1 && reply[0] == 1;
    }
}
