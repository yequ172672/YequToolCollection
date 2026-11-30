#include "Ipc.h"
#include <array>
#include <climits>

namespace yequ
{
    std::string Utf8(std::wstring_view value)
    {
        if (value.empty()) return {};
        const int size = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, value.data(),
            static_cast<int>(value.size()), nullptr, 0, nullptr, nullptr);
        if (!size) Win32Error("Encode UTF-8");
        std::string bytes(size, '\0');
        if (!WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, value.data(),
            static_cast<int>(value.size()), bytes.data(), size, nullptr, nullptr)) Win32Error("Encode UTF-8");
        return bytes;
    }

    std::wstring Wide(std::string_view value)
    {
        if (value.empty()) return {};
        const int size = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(),
            static_cast<int>(value.size()), nullptr, 0);
        if (!size) Win32Error("Decode UTF-8");
        std::wstring chars(size, L'\0');
        if (!MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(),
            static_cast<int>(value.size()), chars.data(), size)) Win32Error("Decode UTF-8");
        return chars;
    }

    std::wstring Field(const Json& object, std::wstring_view name, std::wstring_view fallback)
    {
        return std::wstring(object.GetNamedString(name, fallback));
    }

    void Set(const Json& object, std::wstring_view name, std::wstring_view value)
    {
        object.SetNamedValue(name, Value::CreateStringValue(value));
    }

    void Set(const Json& object, std::wstring_view name, unsigned value)
    {
        object.SetNamedValue(name, Value::CreateNumberValue(value));
    }

    Json ParseJson(std::string_view bytes)
    {
        return Json::Parse(Wide(bytes));
    }

    Json Envelope(std::wstring_view type, const Json& payload, std::wstring_view id, std::wstring_view replyTo)
    {
        Json envelope;
        Set(envelope, L"version", 1u);
        Set(envelope, L"type", type);
        if (!id.empty()) Set(envelope, L"id", id);
        if (!replyTo.empty()) Set(envelope, L"replyTo", replyTo);
        if (payload) envelope.SetNamedValue(L"payload", payload);
        return envelope;
    }

    bool ValidEnvelope(const Json& envelope)
    {
        const auto token = [](std::wstring_view value)
        {
            return !value.empty() && value.size() <= 128 && std::ranges::all_of(value, [](wchar_t ch)
            {
                return (ch >= L'a' && ch <= L'z') || (ch >= L'A' && ch <= L'Z') ||
                    (ch >= L'0' && ch <= L'9') || ch == L'.' || ch == L'_' || ch == L'-';
            });
        };
        const bool id = envelope.HasKey(L"id"), reply = envelope.HasKey(L"replyTo");
        const auto validOptionalToken = [&](std::wstring_view key)
        {
            const auto value = envelope.GetNamedValue(key, nullptr);
            return !value || value.ValueType() == json::JsonValueType::Null ||
                (value.ValueType() == json::JsonValueType::String && token(value.GetString()));
        };
        const auto payload = envelope.GetNamedValue(L"payload", nullptr);
        return envelope.GetNamedNumber(L"version", 0) == 1 && token(Field(envelope, L"type")) &&
            validOptionalToken(L"id") && validOptionalToken(L"replyTo") &&
            !(id && reply && !Field(envelope, L"id").empty() && !Field(envelope, L"replyTo").empty()) &&
            (!payload || payload.ValueType() == json::JsonValueType::Null ||
                payload.ValueType() == json::JsonValueType::Object);
    }

    DWORD DecodeLength(std::span<const char, 4> bytes)
    {
        DWORD length = 0;
        for (unsigned index = 0; index < bytes.size(); ++index)
            length |= static_cast<DWORD>(static_cast<unsigned char>(bytes[index])) << (index * 8);
        return length;
    }

    std::string EncodeFrame(std::string_view body)
    {
        if (body.empty() || body.size() > MaximumFrameSize) throw std::invalid_argument("Invalid frame length.");
        std::string frame(4, '\0');
        for (unsigned index = 0; index < 4; ++index)
            frame[index] = static_cast<char>((body.size() >> (index * 8)) & 0xff);
        frame.append(body);
        return frame;
    }

    PipeIo::PipeIo(HANDLE pipe, HANDLE stop, ULONGLONG deadline) : pipe_(pipe), stop_(stop), deadline_(deadline) {}

    bool PipeIo::Transfer(Operation operation, void* data, DWORD size, DWORD& count) const
    {
        count = 0;
        Handle event(CreateEventW(nullptr, TRUE, FALSE, nullptr));
        if (!event || (stop_ && WaitForSingleObject(stop_, 0) == WAIT_OBJECT_0)) return false;
        const auto now = GetTickCount64();
        if (now >= deadline_) return false;

        OVERLAPPED overlapped{};
        overlapped.hEvent = event.get();
        BOOL complete = FALSE;
        switch (operation)
        {
        case Operation::Connect: complete = ConnectNamedPipe(pipe_, &overlapped); break;
        case Operation::Read: complete = ReadFile(pipe_, data, size, nullptr, &overlapped); break;
        case Operation::Write: complete = WriteFile(pipe_, data, size, nullptr, &overlapped); break;
        }
        if (!complete)
        {
            const DWORD error = GetLastError();
            if (operation == Operation::Connect && error == ERROR_PIPE_CONNECTED) return true;
            if (error != ERROR_IO_PENDING) return false;
            const HANDLE handles[] = { event.get(), stop_ };
            const auto timeout = static_cast<DWORD>(std::min<ULONGLONG>(deadline_ - now, INFINITE - 1));
            if (WaitForMultipleObjects(stop_ ? 2 : 1, handles, FALSE, timeout) != WAIT_OBJECT_0)
            {
                CancelIoEx(pipe_, &overlapped);
                GetOverlappedResult(pipe_, &overlapped, &count, TRUE);
                return false;
            }
        }
        return GetOverlappedResult(pipe_, &overlapped, &count, FALSE) != FALSE;
    }

    bool PipeIo::Connect() const
    {
        DWORD count;
        return Transfer(Operation::Connect, nullptr, 0, count);
    }

    bool PipeIo::ReadExact(std::span<char> bytes) const
    {
        while (!bytes.empty())
        {
            DWORD count;
            if (!Transfer(Operation::Read, bytes.data(), static_cast<DWORD>(bytes.size()), count) || !count)
                return false;
            bytes = bytes.subspan(count);
        }
        return true;
    }

    bool PipeIo::WriteExact(std::string_view bytes) const
    {
        while (!bytes.empty())
        {
            DWORD count;
            if (!Transfer(Operation::Write, const_cast<char*>(bytes.data()), static_cast<DWORD>(bytes.size()), count) ||
                !count) return false;
            bytes.remove_prefix(count);
        }
        return true;
    }

    bool PipeIo::ReadMessage(std::span<char> buffer, DWORD& count) const
    {
        // ERROR_MORE_DATA is a failure here. One message must fit the endpoint's bound.
        return Transfer(Operation::Read, buffer.data(), static_cast<DWORD>(buffer.size()), count) && count != 0;
    }

    bool PipeIo::WriteMessage(std::string_view bytes) const
    {
        DWORD count;
        return Transfer(Operation::Write, const_cast<char*>(bytes.data()), static_cast<DWORD>(bytes.size()), count) &&
            count == bytes.size();
    }
}
