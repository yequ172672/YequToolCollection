#include "Ipc.h"

#include <array>
#include <sddl.h>

namespace yequ
{
    PipeServer::PipeServer(const PipeIdentity& instance, std::wstring name, bool messageMode, bool optional, Exchange exchange)
        : stop_(CreateEventW(nullptr, TRUE, FALSE, nullptr))
    {
        if (!stop_) Win32Error("Create pipe stop event");
        PSECURITY_DESCRIPTOR raw = nullptr;
        const auto sddl = L"O:" + instance.sid + L"D:P(A;;GA;;;" + instance.sid + L")";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl.c_str(), SDDL_REVISION_1, &raw, nullptr))
            Win32Error("Build pipe DACL");
        std::unique_ptr<void, decltype(&LocalFree)> descriptor(raw, LocalFree);
        SECURITY_ATTRIBUTES security{ sizeof(security), raw, FALSE };
        const DWORD mode = messageMode ? PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE : PIPE_TYPE_BYTE | PIPE_READMODE_BYTE;
        pipe_.reset(CreateNamedPipeW(PipePath(name).c_str(),
            PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
            mode | PIPE_REJECT_REMOTE_CLIENTS, 1, 65536, 65536, 0, &security));
        if (!pipe_)
        {
            const DWORD error = GetLastError();
            if (optional && (error == ERROR_ACCESS_DENIED || error == ERROR_PIPE_BUSY)) return;
            Win32Error("CreateNamedPipe", error);
        }
        worker_ = std::thread([this, session = instance.session, exchange = std::move(exchange)]
        {
            winrt::init_apartment();
            while (WaitForSingleObject(stop_.get(), 0) == WAIT_TIMEOUT)
            {
                const PipeIo io(pipe_.get(), stop_.get(), MAXULONGLONG);
                if (!io.Connect())
                {
                    if (WaitForSingleObject(stop_.get(), 20) != WAIT_TIMEOUT) break;
                    DisconnectNamedPipe(pipe_.get());
                    continue;
                }
                ULONG pid = 0, pipeSession = 0;
                DWORD processSession = 0;
                if (GetNamedPipeClientProcessId(pipe_.get(), &pid) && GetNamedPipeClientSessionId(pipe_.get(), &pipeSession) &&
                    pipeSession == session && ProcessIdToSessionId(pid, &processSession) && processSession == session)
                {
                    try { exchange(pipe_.get(), stop_.get(), pid); }
                    catch (...) { OutputDebugStringW(L"YequToolCollection pipe exchange ended.\n"); }
                }
                DisconnectNamedPipe(pipe_.get());
            }
            winrt::uninit_apartment();
        });
    }

    PipeServer::~PipeServer() { Stop(); }

    void PipeServer::Stop()
    {
        SetEvent(stop_.get());
        if (worker_.joinable()) worker_.join();
        pipe_.reset();
    }

    ControlServer::ControlServer(const PipeIdentity& instance, Authenticate authenticate, Receive receive)
        : wake_(CreateEventW(nullptr, FALSE, FALSE, nullptr))
    {
        if (!wake_) Win32Error("Create control wake event");
        server_ = std::make_unique<PipeServer>(instance, instance.name + L".Control.v1", false, false,
            [this, sid = instance.sid, authenticate = std::move(authenticate), receive = std::move(receive)]
            (HANDLE pipe, HANDLE stopping, DWORD pid)
        {
            if (!authenticate(pid) || UserSid(pid) != sid) return;
            Handle done(CreateEventW(nullptr, TRUE, FALSE, nullptr));
            if (!done) return;
            const HANDLE signals[] = { stopping, done.get(), wake_.get() };
            std::thread writer([&]
            {
                while (WaitForMultipleObjects(3, signals, FALSE, INFINITE) == WAIT_OBJECT_0 + 2)
                {
                    for (;;)
                    {
                        std::string frame;
                        {
                            std::lock_guard lock(mutex_);
                            if (outgoing_.empty()) break;
                            frame = std::move(outgoing_.front());
                            outgoing_.pop_front();
                            queuedBytes_ -= frame.size();
                        }
                        if (!PipeIo(pipe, done.get(), GetTickCount64() + 2000).WriteExact(frame))
                        {
                            SetEvent(done.get());
                            return;
                        }
                    }
                }
                SetEvent(done.get());
            });

            {
                std::lock_guard lock(mutex_);
                connected_ = pid;
            }

            try
            {
                while (true)
                {
                    std::array<char, 4> prefix{};
                    const PipeIo header(pipe, done.get(), MAXULONGLONG);
                    if (!header.ReadExact(std::span(prefix).first(1))) break;
                    const PipeIo rest(pipe, done.get(), GetTickCount64() + 2000);
                    if (!rest.ReadExact(std::span(prefix).subspan(1))) break;
                    const DWORD length = DecodeLength(prefix);
                    if (!length || length > MaximumFrameSize) break;
                    std::string body(length, '\0');
                    if (!rest.ReadExact(body)) break;
                    receive(pid, std::move(body));
                }
            }
            catch (...) { OutputDebugStringW(L"YequToolCollection control read ended.\n"); }
            SetEvent(done.get());
            writer.join();
            {
                std::lock_guard lock(mutex_);
                connected_ = 0;
                outgoing_.clear();
                queuedBytes_ = 0;
            }
            receive(pid, {});
        });
    }

    ControlServer::~ControlServer() { Stop(); }

    void ControlServer::Stop() { server_->Stop(); }

    bool ControlServer::Send(DWORD pid, const Json& message)
    {
        if (!pid) return false;
        auto frame = EncodeFrame(Utf8(message.Stringify()));
        std::lock_guard lock(mutex_);
        if (connected_ != pid || queuedBytes_ + frame.size() > 4 * MaximumFrameSize || outgoing_.size() >= 256)
            return false;
        queuedBytes_ += frame.size();
        outgoing_.push_back(std::move(frame));
        SetEvent(wake_.get());
        return true;
    }
}
