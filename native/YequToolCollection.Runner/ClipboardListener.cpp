#include "Runner.h"

namespace yequ
{
    ClipboardListener::ClipboardListener(HWND window) : window_(window)
    {
        if (!AddClipboardFormatListener(window_)) Win32Error("AddClipboardFormatListener");
    }

    ClipboardListener::~ClipboardListener()
    {
        RemoveClipboardFormatListener(window_);
    }

    DWORD ClipboardListener::Sequence()
    {
        return GetClipboardSequenceNumber();
    }
}
