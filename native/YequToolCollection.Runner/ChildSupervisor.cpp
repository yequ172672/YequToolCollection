#include "Runner.h"

namespace yequ
{
    ChildSupervisor::ChildSupervisor(std::filesystem::path application, std::filesystem::path profile)
        : job_(CreateJobObjectW(nullptr, nullptr)), application_(std::move(application)), profile_(std::move(profile))
    {
        if (!job_) Win32Error("CreateJobObject");
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION policy{};
        // Allow user-launched external apps (Start Menu, Yanzi, browsers, etc.) spawned by UIHost
        // to break away automatically so stopping or updating Runner never kills unrelated apps.
        policy.BasicLimitInformation.LimitFlags =
            JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK;
        if (!SetInformationJobObject(job_.get(), JobObjectExtendedLimitInformation, &policy, sizeof(policy)))
            Win32Error("SetInformationJobObject");
    }

    void ChildSupervisor::Tick()
    {
        if (process_)
        {
            if (WaitForSingleObject(process_.get(), 0) == WAIT_TIMEOUT) return;
            ScheduleRestart();
        }
        if (GetTickCount64() < nextStart_) return;

        std::wstring args = Quote(application_.native()) + L" --runner-child --background --no-install --profile " +
            Quote(profile_.native());
        STARTUPINFOW info{};
        info.cb = sizeof(info);
        PROCESS_INFORMATION process{};
        if (!CreateProcessW(application_.c_str(), args.data(), nullptr, nullptr, FALSE, CREATE_SUSPENDED, nullptr,
            application_.parent_path().c_str(), &info, &process))
        {
            OutputDebugStringW(L"YequToolCollection could not launch legacyHost.\n");
            ScheduleRestart();
            return;
        }
        process_.reset(process.hProcess);
        Handle thread(process.hThread);
        pid_ = process.dwProcessId;
        startedAt_ = GetTickCount64();
        if (!AssignProcessToJobObject(job_.get(), process_.get()) || ResumeThread(thread.get()) == DWORD(-1))
        {
            Recycle();
            return;
        }
        GrantForeground();
    }

    void ChildSupervisor::Ready()
    {
        ready_ = true;
    }

    void ChildSupervisor::ScheduleRestart()
    {
        if (ready_ && GetTickCount64() - startedAt_ >= 30'000) failures_ = 0;
        process_.reset();
        pid_ = 0;
        ready_ = false;
        const ULONGLONG delay = std::min<ULONGLONG>(30'000, 500ULL << failures_);
        failures_ = std::min(failures_ + 1, 6u);
        nextStart_ = GetTickCount64() + delay;
    }

    void ChildSupervisor::Recycle()
    {
        if (process_)
        {
            TerminateProcess(process_.get(), 1);
            WaitForSingleObject(process_.get(), 1000);
        }
        ScheduleRestart();
    }

    void ChildSupervisor::GrantForeground() const
    {
        if (const auto pid = Pid()) AllowSetForegroundWindow(pid);
    }

    void ChildSupervisor::Stop()
    {
        if (process_ && WaitForSingleObject(process_.get(), 3000) == WAIT_TIMEOUT)
            TerminateProcess(process_.get(), 1);
        process_.reset();
        pid_ = 0;
    }
}
