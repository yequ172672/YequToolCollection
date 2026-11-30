#include "Ipc.h"
#include <wincrypt.h>
#include <array>

namespace yequ
{
    namespace
    {
        std::wstring DecodePath(std::string_view encoded)
        {
            if (encoded.empty()) return {};
            DWORD length = 0;
            if (!CryptStringToBinaryA(encoded.data(), static_cast<DWORD>(encoded.size()),
                CRYPT_STRING_BASE64 | CRYPT_STRING_STRICT, nullptr, &length, nullptr, nullptr)) return {};
            std::string bytes(length, '\0');
            if (!CryptStringToBinaryA(encoded.data(), static_cast<DWORD>(encoded.size()),
                CRYPT_STRING_BASE64 | CRYPT_STRING_STRICT, reinterpret_cast<BYTE*>(bytes.data()), &length, nullptr, nullptr))
                return {};
            bytes.resize(length);
            auto path = Wide(bytes);
            return path.find(L'\0') == std::wstring::npos && path.find_first_not_of(L" \t\r\n") != std::wstring::npos
                ? path : L"";
        }
    }

    std::unique_ptr<PipeServer> StartStartMenuBridge(const PipeIdentity& instance, std::wstring name, bool alias,
        std::function<bool()> available, QueueStartMenu queue)
    {
        return std::make_unique<PipeServer>(instance, std::move(name), true, alias,
            [available = std::move(available), queue = std::move(queue), alias](HANDLE pipe, HANDLE stop, DWORD)
        {
            const PipeIo io(pipe, stop, GetTickCount64() + 75);
            std::array<char, 65536> bytes{};
            DWORD count;
            if (!io.ReadMessage(bytes, count)) return;
            const std::string_view message(bytes.data(), count);
            std::wstring kind, path;
            const bool confirm = message == "SHELL_OPEN";
            if (confirm || message == "OPEN") kind = L"Open";
            else if (!alias)
            {
                for (const auto& [prefix, command] : { std::pair{ std::string_view("ADD_APP\n"), L"AddToAppList" },
                    std::pair{ std::string_view("PIN_TILE\n"), L"PinTile" } })
                {
                    if (!message.starts_with(prefix)) continue;
                    try { path = DecodePath(message.substr(prefix.size())); }
                    catch (const std::system_error&) { }
                    if (!path.empty()) kind = command;
                    break;
                }
            }

            const bool accepted = !kind.empty() && available();
            if (!io.WriteMessage(accepted ? std::string_view("\1", 1) : std::string_view("\0", 1))) return;
            if (accepted && (!confirm || (io.ReadMessage(std::span(bytes).first(1), count) && bytes[0] == 1)))
                queue(std::move(kind), std::move(path));
            io.ReadMessage(std::span(bytes).first(1), count);
        });
    }
}
