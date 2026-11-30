#pragma once
#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#define SCREENSHOT_NATIVE_BUILD
#include "ScreenshotNative.h"

#include <algorithm>
#include <cstring>
#include <limits>
#include <new>
#include <vector>
#include <wrl/client.h>

namespace screenshot {
using Microsoft::WRL::ComPtr;

constexpr HRESULT Cancelled = HRESULT_FROM_WIN32(ERROR_CANCELLED);
constexpr HRESULT Retry = HRESULT_FROM_WIN32(ERROR_RETRY);

inline HRESULT LastErrorOr(DWORD fallback = ERROR_GEN_FAILURE)
{
    const auto error = GetLastError();
    return HRESULT_FROM_WIN32(error ? error : fallback);
}

class PerMonitorDpi {
public:
    PerMonitorDpi() : previous(SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2)) {}
    ~PerMonitorDpi() { if (previous) SetThreadDpiAwarenessContext(previous); }
    explicit operator bool() const { return previous != nullptr; }
private:
    DPI_AWARENESS_CONTEXT previous;
};

template<typename Action>
HRESULT NativeCall(Action action) noexcept
{
    try {
        PerMonitorDpi dpi;
        return dpi ? action() : LastErrorOr();
    } catch (const std::bad_alloc&) {
        return E_OUTOFMEMORY;
    } catch (...) {
        return E_FAIL;
    }
}

inline HRESULT CheckEvent(HANDLE cancelEvent, DWORD timeout = 0)
{
    if (!cancelEvent) return E_INVALIDARG;
    switch (WaitForSingleObject(cancelEvent, timeout)) {
        case WAIT_OBJECT_0: return Cancelled;
        case WAIT_TIMEOUT: return S_OK;
        default: return LastErrorOr();
    }
}

constexpr bool ValidRect(ScreenshotRect rect)
{
    return rect.width > 0 && rect.height > 0 &&
        int64_t(rect.x) + rect.width <= LONG_MAX && int64_t(rect.y) + rect.height <= LONG_MAX;
}

inline RECT Edges(ScreenshotRect rect)
{
    return {rect.x, rect.y, rect.x + rect.width, rect.y + rect.height};
}

inline ScreenshotRect Extent(RECT rect)
{
    return {rect.left, rect.top, rect.right - rect.left, rect.bottom - rect.top};
}

constexpr bool ValidBuffer(ScreenshotRect rect, int stride, uint32_t capacity)
{
    return ValidRect(rect) && stride >= int64_t(rect.width) * 4 &&
        int64_t(stride) * rect.height <= capacity;
}

constexpr size_t PixelOffset(RECT bounds, int stride, LONG x, LONG y)
{
    return size_t(y - bounds.top) * stride + size_t(x - bounds.left) * 4;
}

struct FrameView {
    RECT bounds;
    const uint8_t* pixels;
    int stride;

    const uint8_t* At(LONG x, LONG y) const
    {
        return pixels + PixelOffset(bounds, stride, x, y);
    }
};

struct Frame : FrameView {
    uint8_t* At(LONG x, LONG y) const
    {
        return const_cast<uint8_t*>(FrameView::At(x, y));
    }
};

// A top-down desktop-compatible 32-bit bitmap selected into a memory DC.
class Dib {
public:
    Dib() = default;
    Dib(const Dib&) = delete;
    Dib& operator=(const Dib&) = delete;
    ~Dib()
    {
        if (previous) SelectObject(dc, previous);
        if (bitmap) DeleteObject(bitmap);
        if (dc) DeleteDC(dc);
    }

    HRESULT Create(HDC reference, LONG width, LONG height)
    {
        dc = CreateCompatibleDC(reference);
        if (!dc) return LastErrorOr(ERROR_NOT_ENOUGH_MEMORY);
        BITMAPINFO info{};
        info.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
        info.bmiHeader.biWidth = width;
        info.bmiHeader.biHeight = -height;
        info.bmiHeader.biPlanes = 1;
        info.bmiHeader.biBitCount = 32;
        info.bmiHeader.biCompression = BI_RGB;
        void* bits{};
        bitmap = CreateDIBSection(dc, &info, DIB_RGB_COLORS, &bits, nullptr, 0);
        if (!bitmap) return LastErrorOr(ERROR_NOT_ENOUGH_MEMORY);
        previous = SelectObject(dc, bitmap);
        if (!previous) return LastErrorOr();
        pixels = static_cast<uint8_t*>(bits);
        return S_OK;
    }

    HDC dc{};
    uint8_t* pixels{};
private:
    HBITMAP bitmap{};
    HGDIOBJ previous{};
};

class ScreenDc {
public:
    HDC value = GetDC(nullptr);
    ~ScreenDc() { if (value) ReleaseDC(nullptr, value); }
};

ScreenshotRect DesktopBounds();
UINT MonitorDpi(HMONITOR monitor);
HRESULT CaptureDesktop(Frame destination, ScreenshotBackend backend, HANDLE cancelEvent);
HRESULT CaptureWgcOutput(HMONITOR monitor, RECT monitorBounds, RECT intersection,
    Frame destination, HANDLE cancelEvent);
HRESULT WindowBounds(HWND window, DWORD processId, RECT& bounds);
HRESULT CaptureWindow(HWND window, DWORD processId, Frame destination, HANDLE cancelEvent);
std::vector<ScreenshotSnap> SnapWindows(HWND excluded);
ScreenshotSnap HitTest(const std::vector<ScreenshotSnap>& windows, POINT cursor, bool elements);
HRESULT SelectRegion(uint32_t flags, const FrameView* frozen, ScreenshotSelection& selection, HANDLE cancelEvent);
}
