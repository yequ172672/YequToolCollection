#include "MouseGesture.h"

#include <cstdlib>

namespace yequ
{
    std::optional<std::uint64_t> MouseGestureState::Generation() const
    {
        if (phase_ == MousePhase::Opening || phase_ == MousePhase::Active) return generation_;
        return std::nullopt;
    }

    std::optional<Target> MouseGestureState::Due(ULONGLONG now) const
    {
        if (phase_ == MousePhase::Pending && now >= downAt_ && now - downAt_ >= holdMilliseconds_)
            return target_;
        return std::nullopt;
    }

    std::optional<GestureEnd> MouseGestureState::Observe(const MouseObservation& sample, bool injected,
        std::optional<Target> eligible, unsigned holdMilliseconds, unsigned dragThresholdPixels)
    {
        if (injected) return std::nullopt;
        if (sample.event == MouseEvent::Down)
        {
            if (phase_ != MousePhase::Idle) return std::nullopt;
            if (!eligible)
            {
                phase_ = MousePhase::IgnoreUntilUp;
                return std::nullopt;
            }
            phase_ = MousePhase::Pending;
            downAt_ = sample.time;
            holdMilliseconds_ = holdMilliseconds;
            dragThresholdPixels_ = dragThresholdPixels;
            origin_ = point_ = sample.point;
            target_ = *eligible;
        }
        else if (sample.event == MouseEvent::Up)
        {
            point_ = sample.point;
            return End(MousePhase::Idle,
                phase_ == MousePhase::Active ? MouseEndReason::Released : MouseEndReason::Cancelled);
        }
        else if (phase_ != MousePhase::Idle && phase_ != MousePhase::IgnoreUntilUp)
        {
            point_ = sample.point;
            const auto dx = std::int64_t(point_.x) - origin_.x;
            const auto dy = std::int64_t(point_.y) - origin_.y;
            if (phase_ == MousePhase::Pending &&
                (std::abs(dx) > dragThresholdPixels_ || std::abs(dy) > dragThresholdPixels_))
                phase_ = MousePhase::IgnoreUntilUp;
        }
        return std::nullopt;
    }

    std::optional<GestureStart> MouseGestureState::Advance(ULONGLONG now, bool eligible)
    {
        if (!Due(now)) return std::nullopt;
        if (!eligible)
        {
            phase_ = MousePhase::IgnoreUntilUp;
            return std::nullopt;
        }

        generation_ = generation_ % MaxWireInteger + 1;
        phase_ = MousePhase::Opening;
        return GestureStart{ generation_, origin_, target_ };
    }

    void MouseGestureState::Shown(std::uint64_t generation)
    {
        if (phase_ == MousePhase::Opening && generation_ == generation) phase_ = MousePhase::Active;
    }

    std::optional<GestureEnd> MouseGestureState::Dismiss(std::uint64_t generation)
    {
        if (Generation() != generation) return std::nullopt;
        return End(MousePhase::IgnoreUntilUp, MouseEndReason::Cancelled);
    }

    std::optional<GestureEnd> MouseGestureState::Reset(bool held)
    {
        return End(held ? MousePhase::IgnoreUntilUp : MousePhase::Idle, MouseEndReason::Cancelled);
    }

    std::optional<GestureEnd> MouseGestureState::End(MousePhase next, MouseEndReason reason)
    {
        const auto generation = Generation();
        phase_ = next;
        if (generation) return GestureEnd{ *generation, reason, point_ };
        return std::nullopt;
    }

    bool MouseObservationQueue::Push(const MouseObservation& sample) noexcept
    {
        const auto write = write_.load();
        if (overflow_.load() || write - read_.load() >= Capacity)
        {
            overflow_.store(true);
            return false;
        }
        samples_[write % Capacity] = sample;
        write_.store(write + 1);
        return true;
    }

    bool MouseObservationQueue::DiscardOnOverflow() noexcept
    {
        if (!overflow_.load()) return false;
        Discard();
        overflow_.store(false);
        return true;
    }

    std::optional<MouseObservation> MouseObservationQueue::Pop() noexcept
    {
        const auto read = read_.load();
        if (read == write_.load()) return std::nullopt;
        const auto sample = samples_[read % Capacity];
        read_.store(read + 1);
        return sample;
    }
}
