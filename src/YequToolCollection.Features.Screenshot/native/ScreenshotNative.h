#pragma once
#include <Windows.h>
#include <stdint.h>

#ifdef SCREENSHOT_NATIVE_BUILD
#define SCREENSHOT_API __declspec(dllexport)
#else
#define SCREENSHOT_API __declspec(dllimport)
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct { int32_t x, y, width, height; } ScreenshotRect;
typedef enum { CaptureAuto, CaptureDxgi, CaptureWgc, CaptureGdiPlus } ScreenshotBackend;
typedef enum { SelectorWindowSnap = 1, SelectorElementSnap = 2, SelectorMagnifier = 4, SelectorColorPicker = 8, SelectorConfirmOnRelease = 16 } SelectorFlags;
typedef enum { SelectionRegion, SelectionColor } SelectionKind;
typedef struct {
    uint32_t kind;
    ScreenshotRect region;
    int32_t cursorX, cursorY;
    uint32_t argb;  // 0xAARRGGBB, sampled at the physical cursor position
} ScreenshotSelection;
typedef struct {
    ScreenshotRect region;
    HWND window;
    uint32_t isUiElement;
} ScreenshotSnap;

// Synchronous v1 calls borrow all buffers and handles until return. Only S_OK
// publishes output. cancelEvent is a caller-owned manual-reset event. Escape
// or a signaled event returns HRESULT_FROM_WIN32(ERROR_CANCELLED).
// Capture composes monitor intersections in desktop pixels into top-down,
// straight-alpha BGRA32. For mixed DPI, report the origin monitor's DPI.
SCREENSHOT_API HRESULT __cdecl ScreenshotCaptureV1(
    ScreenshotRect desktop, uint32_t backend, uint8_t* pixels, int32_t stride,
    uint32_t capacity, double* dpiX, double* dpiY, HANDLE cancelEvent);

// Selector owns its Win32 message loop on the calling thread, uses per-monitor
// DPI and returns either physical selection bounds or a color pick.
SCREENSHOT_API HRESULT __cdecl ScreenshotSelectV1(
    uint32_t flags, ScreenshotSelection* selection, HANDLE cancelEvent);

// Geometry is physical. A null cursor uses the current pointer position, or
// the primary monitor if the input desktop is unavailable.
SCREENSHOT_API HRESULT __cdecl ScreenshotDesktopBoundsV1(ScreenshotRect* desktop);
SCREENSHOT_API HRESULT __cdecl ScreenshotMonitorBoundsV1(const POINT* cursor, ScreenshotRect* desktop);
SCREENSHOT_API HRESULT __cdecl ScreenshotMonitorDpiV1(POINT cursor, uint32_t* dpi);
SCREENSHOT_API HRESULT __cdecl ScreenshotWindowBoundsV1(HWND window, uint32_t processId, ScreenshotRect* desktop);
SCREENSHOT_API HRESULT __cdecl ScreenshotCaptureWindowV1(
    HWND window, uint32_t processId, ScreenshotRect desktop, uint8_t* pixels, int32_t stride,
    uint32_t capacity, double* dpiX, double* dpiY, HANDLE cancelEvent);

// S_FALSE means there is no snap target. includeElements is 0 or 1.
SCREENSHOT_API HRESULT __cdecl ScreenshotHitTestV1(
    POINT cursor, uint32_t includeElements, HWND excludedOverlay, ScreenshotSnap* snap);

// Display a caller-owned frozen frame in physical desktop coordinates.
SCREENSHOT_API HRESULT __cdecl ScreenshotSelectFrameV1(
    uint32_t flags, ScreenshotRect desktop, const uint8_t* pixels, int32_t stride,
    uint32_t capacity, ScreenshotSelection* selection, HANDLE cancelEvent);

#ifdef __cplusplus
}
#endif
