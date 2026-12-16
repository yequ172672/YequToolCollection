#include "CaptureInternal.h"
#include "ScreenRecorder.h"

using namespace screenshot;

static_assert(sizeof(ScreenshotRect) == 16 && sizeof(POINT) == 8 &&
    sizeof(ScreenshotSelection) == 32 && sizeof(ScreenshotSnap) == 32 &&
    sizeof(ScreenshotRecordConfig) == 48 && sizeof(ScreenshotRecordStats) == 32);

namespace {
constexpr uint32_t ValidSelectorFlags = SelectorWindowSnap | SelectorElementSnap | SelectorMagnifier | SelectorColorPicker | SelectorConfirmOnRelease;
}

HRESULT __cdecl ScreenshotDesktopBoundsV1(ScreenshotRect* desktop)
{
    if (!desktop) return E_POINTER;
    return NativeCall([&]() -> HRESULT {
        const auto bounds = DesktopBounds();
        if (!ValidRect(bounds)) return HRESULT_FROM_WIN32(ERROR_INVALID_DATA);
        *desktop = bounds;
        return S_OK;
    });
}

HRESULT __cdecl ScreenshotMonitorBoundsV1(const POINT* cursor, ScreenshotRect* desktop)
{
    if (!desktop) return E_POINTER;
    return NativeCall([&]() -> HRESULT {
        POINT point{};
        if (cursor) point = *cursor;
        else if (!GetCursorPos(&point)) point = {}; // The primary monitor contains (0, 0).

        const HMONITOR monitor = MonitorFromPoint(point, MONITOR_DEFAULTTONEAREST);
        if (!monitor) return HRESULT_FROM_WIN32(ERROR_INVALID_MONITOR_HANDLE);
        MONITORINFO info{sizeof(info)};
        SetLastError(ERROR_SUCCESS);
        if (!GetMonitorInfoW(monitor, &info)) return LastErrorOr(ERROR_INVALID_MONITOR_HANDLE);
        *desktop = Extent(info.rcMonitor);
        return S_OK;
    });
}

HRESULT __cdecl ScreenshotWindowBoundsV1(HWND window, uint32_t processId, ScreenshotRect* desktop)
{
    if (!desktop) return E_POINTER;
    return NativeCall([&] {
        RECT bounds{};
        const HRESULT status = WindowBounds(window, processId, bounds);
        if (SUCCEEDED(status)) *desktop = Extent(bounds);
        return status;
    });
}

HRESULT __cdecl ScreenshotMonitorDpiV1(POINT cursor, uint32_t* dpi)
{
    if (!dpi) return E_POINTER;
    return NativeCall([&]() -> HRESULT {
        *dpi = MonitorDpi(MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST));
        return S_OK;
    });
}

HRESULT __cdecl ScreenshotCaptureV1(ScreenshotRect desktop, uint32_t backend,
    uint8_t* pixels, int32_t stride, uint32_t capacity, double* dpiX, double* dpiY, HANDLE cancelEvent)
{
    if (!pixels || !dpiX || !dpiY) return E_POINTER;
    if (backend > CaptureGdiPlus || !ValidBuffer(desktop, stride, capacity)) return E_INVALIDARG;
    return NativeCall([&]() -> HRESULT {
        HRESULT status = CheckEvent(cancelEvent);
        if (FAILED(status)) return status;
        const Frame destination{Edges(desktop), pixels, stride};
        status = CaptureDesktop(destination, static_cast<ScreenshotBackend>(backend), cancelEvent);
        if (FAILED(status)) return status;
        const UINT dpi = MonitorDpi(MonitorFromPoint({desktop.x, desktop.y}, MONITOR_DEFAULTTONEAREST));
        status = CheckEvent(cancelEvent);
        if (FAILED(status)) return status;
        *dpiX = *dpiY = dpi;
        return S_OK;
    });
}

HRESULT __cdecl ScreenshotCaptureWindowV1(HWND window, uint32_t processId, ScreenshotRect desktop,
    uint8_t* pixels, int32_t stride, uint32_t capacity, double* dpiX, double* dpiY, HANDLE cancelEvent)
{
    if (!pixels || !dpiX || !dpiY) return E_POINTER;
    if (!ValidBuffer(desktop, stride, capacity)) return E_INVALIDARG;
    return NativeCall([&]() -> HRESULT {
        HRESULT status = CheckEvent(cancelEvent);
        if (FAILED(status)) return status;
        const Frame destination{Edges(desktop), pixels, stride};
        status = CaptureWindow(window, processId, destination, cancelEvent);
        if (FAILED(status)) return status;
        const UINT dpi = MonitorDpi(MonitorFromPoint({desktop.x, desktop.y}, MONITOR_DEFAULTTONEAREST));
        status = CheckEvent(cancelEvent);
        if (FAILED(status)) return status;
        *dpiX = *dpiY = dpi;
        return S_OK;
    });
}

HRESULT __cdecl ScreenshotHitTestV1(POINT cursor, uint32_t includeElements, HWND excludedOverlay, ScreenshotSnap* snap)
{
    if (!snap) return E_POINTER;
    if (includeElements > 1) return E_INVALIDARG;
    return NativeCall([&]() -> HRESULT {
        const auto target = HitTest(SnapWindows(excludedOverlay), cursor, includeElements != 0);
        if (!target.window) return S_FALSE;
        *snap = target;
        return S_OK;
    });
}

HRESULT __cdecl ScreenshotSelectV1(uint32_t flags, ScreenshotSelection* selection, HANDLE cancelEvent)
{
    if (!selection) return E_POINTER;
    if (flags & ~ValidSelectorFlags) return E_INVALIDARG;
    return NativeCall([&] {
        const HRESULT status = CheckEvent(cancelEvent);
        return FAILED(status) ? status : SelectRegion(flags, nullptr, *selection, cancelEvent);
    });
}

HRESULT __cdecl ScreenshotSelectFrameV1(uint32_t flags, ScreenshotRect desktop, const uint8_t* pixels,
    int32_t stride, uint32_t capacity, ScreenshotSelection* selection, HANDLE cancelEvent)
{
    if (!selection || !pixels) return E_POINTER;
    if ((flags & ~ValidSelectorFlags) || !ValidBuffer(desktop, stride, capacity)) return E_INVALIDARG;
    return NativeCall([&] {
        const HRESULT status = CheckEvent(cancelEvent);
        if (FAILED(status)) return status;
        const FrameView frozen{Edges(desktop), pixels, stride};
        return SelectRegion(flags, &frozen, *selection, cancelEvent);
    });
}

HRESULT __cdecl ScreenshotRecordStartV1(
    const ScreenshotRecordConfig* config, const wchar_t* outputPath, void** sessionHandle)
{
    if (!config || !outputPath || !sessionHandle) return E_POINTER;
    *sessionHandle = nullptr;
    return NativeCall([&]() -> HRESULT {
        RecordSession* session = nullptr;
        const HRESULT status = StartRecordSession(*config, outputPath, &session);
        if (SUCCEEDED(status)) *sessionHandle = session;
        return status;
    });
}

HRESULT __cdecl ScreenshotRecordSetPausedV1(void* sessionHandle, uint32_t paused)
{
    if (!sessionHandle) return E_INVALIDARG;
    return NativeCall([&]() -> HRESULT {
        return SetRecordSessionPaused(static_cast<RecordSession*>(sessionHandle), paused != 0);
    });
}

HRESULT __cdecl ScreenshotRecordGetStatsV1(void* sessionHandle, ScreenshotRecordStats* stats)
{
    if (!sessionHandle) return E_INVALIDARG;
    if (!stats) return E_POINTER;
    return NativeCall([&]() -> HRESULT {
        return GetRecordSessionStats(static_cast<RecordSession*>(sessionHandle), stats);
    });
}

HRESULT __cdecl ScreenshotRecordStopV1(void* sessionHandle, uint32_t discardOutput)
{
    if (!sessionHandle) return E_INVALIDARG;
    return NativeCall([&]() -> HRESULT {
        return StopRecordSession(static_cast<RecordSession*>(sessionHandle), discardOutput != 0);
    });
}

HRESULT __cdecl ScreenshotExtractVideoFramesV1(
    const wchar_t* mp4Path, uint32_t targetFps, uint32_t maxWidth,
    ScreenshotVideoFrameCallback callback, void* context, HANDLE cancelEvent)
{
    if (!mp4Path || !callback) return E_POINTER;
    return NativeCall([&]() -> HRESULT {
        return ExtractVideoFrames(mp4Path, targetFps, maxWidth, callback, context, cancelEvent);
    });
}
