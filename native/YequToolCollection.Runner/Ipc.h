#pragma once

#include "Runner.h"
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Data.Json.h>

#include <deque>
#include <mutex>
#include <span>

namespace yequ
{
    namespace json = winrt::Windows::Data::Json;
    using Json = json::JsonObject;
    using Value = json::JsonValue;
    using Array = json::JsonArray;

    constexpr DWORD MaximumFrameSize = 1'048'576;

    std::string Utf8(std::wstring_view value);
    std::wstring Wide(std::string_view value);
    std::wstring Field(const Json& object, std::wstring_view name, std::wstring_view fallback = L"");
    void Set(const Json& object, std::wstring_view name, std::wstring_view value);
    void Set(const Json& object, std::wstring_view name, unsigned value);
    Json ParseJson(std::string_view bytes);
    Json Envelope(std::wstring_view type, const Json& payload = nullptr, std::wstring_view id = {},
        std::wstring_view replyTo = {});
    bool ValidEnvelope(const Json& envelope);
    std::string EncodeFrame(std::string_view body);
    DWORD DecodeLength(std::span<const char, 4> bytes);

    class PipeIo
    {
    public:
        PipeIo(HANDLE pipe, HANDLE stop, ULONGLONG deadline);
        bool Connect() const;
        bool ReadExact(std::span<char> bytes) const;
        bool WriteExact(std::string_view bytes) const;
        bool ReadMessage(std::span<char> buffer, DWORD& count) const;
        bool WriteMessage(std::string_view bytes) const;

    private:
        enum class Operation { Connect, Read, Write };
        bool Transfer(Operation operation, void* data, DWORD size, DWORD& count) const;
        HANDLE pipe_, stop_;
        ULONGLONG deadline_;
    };

    class PipeServer
    {
    public:
        using Exchange = std::function<void(HANDLE, HANDLE, DWORD)>;
        PipeServer(const PipeIdentity& instance, std::wstring name, bool messageMode, bool optional, Exchange exchange);
        ~PipeServer();
        void Stop();

    private:
        Handle pipe_, stop_;
        std::thread worker_;
    };

    class ControlServer
    {
    public:
        using Receive = std::function<void(DWORD, std::string)>;
        using Authenticate = std::function<bool(DWORD)>;
        ControlServer(const PipeIdentity& instance, Authenticate authenticate, Receive receive);
        ~ControlServer();
        bool Send(DWORD pid, const Json& message);
        void Stop();

    private:
        mutable std::mutex mutex_;
        DWORD connected_ = 0;
        size_t queuedBytes_ = 0;
        std::deque<std::string> outgoing_;
        Handle wake_;
        std::unique_ptr<PipeServer> server_;
    };

    using QueueActivation = std::function<void(Activation)>;
    using QueueStartMenu = std::function<bool(std::wstring, std::wstring)>;
    std::unique_ptr<PipeServer> StartLegacyActivation(const PipeIdentity& instance, QueueActivation queue);
    std::unique_ptr<PipeServer> StartStartMenuBridge(const PipeIdentity& instance, std::wstring name, bool alias,
        std::function<bool()> available, QueueStartMenu queue);
}
