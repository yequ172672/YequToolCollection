#include "Runner.h"

namespace yequ
{
    void KeyboardGestureState::Reset() noexcept
    {
        std::fill(std::begin(down_), std::end(down_), false);
        downCount_ = 0;
        candidate_ = false;
        consumedV_ = false;
        maskRelease_ = false;
    }

    bool KeyboardGestureState::NonWinModifierDown() const noexcept
    {
        for (const unsigned mod : { VK_SHIFT, VK_LSHIFT, VK_RSHIFT, VK_CONTROL, VK_LCONTROL, VK_RCONTROL,
            VK_MENU, VK_LMENU, VK_RMENU })
        {
            if (down_[mod]) return true;
        }
        return false;
    }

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
        if (consumedV_ && pressed && !winDown() && key != VK_LWIN && key != VK_RWIN)
        {
            consumedV_ = false;
            if (down_['V'])
            {
                down_['V'] = false;
                --downCount_;
            }
        }
        if (!changed) return {};

        if (key == VK_LWIN || key == VK_RWIN)
        {
            if (pressed)
            {
                const bool otherWinDown = (key == VK_LWIN ? down_[VK_RWIN] : down_[VK_LWIN]);
                candidate_ = !recording && !otherWinDown && !NonWinModifierDown();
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
        const bool onlyOneWinDown = down_[VK_LWIN] != down_[VK_RWIN];
        const bool capture = key == 'V' && winV && !recording && onlyOneWinDown && !NonWinModifierDown();
        candidate_ = false;
        if (!capture) return {};
        maskRelease_ = consumedV_ = true;
        return { true, Gesture::WinV, false };
    }
}
