#include "Runner.h"

namespace yequ
{
    KeyDecision KeyboardGestureState::Process(unsigned key, bool pressed, bool injected, bool bareWin,
        bool winV, bool recording)
    {
        if (injected || key >= std::size(down_)) return {};
        const auto winDown = [this] { return down_[VK_LWIN] || down_[VK_RWIN]; };
        const bool winWasDown = winDown();
        const bool changed = down_[key] != pressed;
        if (changed)
        {
            down_[key] = pressed;
            if (pressed) ++downCount_;
            else --downCount_;
        }
        if (recording) candidate_ = false;

        if (key == 'V' && consumedV_)
        {
            if (!pressed) consumedV_ = false;
            return { true, {}, false };
        }
        if (!changed) return {};

        if (key == VK_LWIN || key == VK_RWIN)
        {
            if (pressed)
            {
                candidate_ = downCount_ == 1 && !recording;
                return {};
            }

            const bool activate = candidate_ && bareWin && !recording;
            candidate_ = false;
            if (winDown()) return {};
            const bool mask = activate || maskRelease_;
            maskRelease_ = false;
            return { mask, activate ? std::optional(Gesture::BareWin) : std::nullopt, mask };
        }

        if (!pressed || !winWasDown) return {};
        const bool capture = downCount_ == 2 && key == 'V' && winV && !recording;
        candidate_ = false;
        if (!capture) return {};
        maskRelease_ = consumedV_ = true;
        return { true, Gesture::WinV, false };
    }
}
