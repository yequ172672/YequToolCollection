#pragma once

#include "Runner.h"

#include <array>
#include <cstdint>

namespace yequ
{
    enum class MousePhase { Idle, Pending, Opening, Active, IgnoreUntilUp };
    enum class MouseEvent { Down, Move, Up };
    enum class MouseEndReason { Released, Cancelled };

    // Windows.Data.Json stores numbers as doubles.
    constexpr std::uint64_t MaxWireInteger = 9'007'199'254'740'991;

    struct MouseObservation
    {
        MouseEvent event;
        POINT point;
        ULONGLONG time;
        HWND foreground = nullptr;
        std::uint64_t epoch = 0;
    };

    struct MouseHoldSettings
    {
        unsigned holdMilliseconds = 350;
        unsigned dragThresholdPixels = 8;
        bool excludeFullscreen = true;
        std::vector<std::wstring> excludedProcesses;
        bool Allows(bool fullscreen, std::wstring_view process) const;
    };

    struct GestureStart
    {
        std::uint64_t generation;
        POINT point;
        Target target;
    };

    struct GestureEnd
    {
        std::uint64_t generation;
        MouseEndReason reason;
        POINT point;
    };

    class MouseGestureState
    {
    public:
        MousePhase Phase() const { return phase_; }
        std::optional<std::uint64_t> Generation() const;
        std::optional<Target> Due(ULONGLONG now) const;

        std::optional<GestureEnd> Observe(const MouseObservation& sample, bool injected,
            std::optional<Target> eligible = {}, unsigned holdMilliseconds = 350, unsigned dragThresholdPixels = 8);
        std::optional<GestureStart> Advance(ULONGLONG now, bool eligible);
        void Shown(std::uint64_t generation);
        std::optional<GestureEnd> Dismiss(std::uint64_t generation);
        std::optional<GestureEnd> Reset(bool held);

    private:
        std::optional<GestureEnd> End(MousePhase next, MouseEndReason reason);

        MousePhase phase_ = MousePhase::Idle;
        ULONGLONG downAt_ = 0;
        unsigned holdMilliseconds_ = 0, dragThresholdPixels_ = 0;
        POINT origin_{}, point_{};
        Target target_{};
        std::uint64_t generation_ = 0;
    };

    // One producer (hook thread), one consumer (Runner thread).
    class MouseObservationQueue
    {
    public:
        static constexpr size_t Capacity = 512;
        bool Push(const MouseObservation& sample) noexcept;
        std::optional<MouseObservation> Pop() noexcept;
        bool Empty() const noexcept { return read_.load() == write_.load(); }
        bool DiscardOnOverflow() noexcept;
        void Discard() noexcept { read_.store(write_.load()); }

    private:
        std::array<MouseObservation, Capacity> samples_{};
        std::atomic_size_t read_ = 0, write_ = 0;
        std::atomic_bool overflow_ = false;
    };

    class MouseGestureHook
    {
    public:
        explicit MouseGestureHook(HWND window);
        ~MouseGestureHook();
        DWORD Error() const { return error_; }
        void Enable(bool enabled) noexcept;
        void BeginDrain() noexcept { wakePosted_.store(false); }
        std::optional<MouseObservation> Pop() noexcept { return queue_.Pop(); }
        void Discard() noexcept { queue_.Discard(); }
        bool Empty() const noexcept { return queue_.Empty(); }
        bool DiscardOnOverflow() noexcept { return queue_.DiscardOnOverflow(); }
        bool Held() const noexcept { return held_.load(); }
        std::uint64_t Epoch() const noexcept { return epoch_.load(); }

    private:
        static LRESULT CALLBACK Filter(int code, WPARAM message, LPARAM data);
        void Run() noexcept;
        void Observe(WPARAM message, const MSLLHOOKSTRUCT& mouse) noexcept;

        static thread_local MouseGestureHook* active_;
        HWND window_;
        Handle ready_, stop_;
        DWORD error_ = ERROR_SUCCESS;
        MouseObservationQueue queue_;
        std::atomic_bool held_ = false, wakePosted_ = false;
        std::atomic_uint64_t epoch_ = 0;
        std::thread worker_;
    };
}
