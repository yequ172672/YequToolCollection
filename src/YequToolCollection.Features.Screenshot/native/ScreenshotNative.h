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

typedef enum { RecordCodecH264 = 0, RecordCodecHevc = 1 } ScreenshotRecordCodec;

typedef struct {
    ScreenshotRect region;
    uint32_t fps;
    uint32_t captureCursor;
    uint32_t captureSystemAudio;
    uint32_t captureMicrophone;
    uint32_t codec;
    uint32_t bitrateBps;
    uint32_t maxBitrateBps;
    uint32_t quality;
} ScreenshotRecordConfig;

typedef struct {
    int64_t elapsed100ns;
    uint64_t videoFrames;
    uint32_t isPaused;
    uint32_t hasSystemAudio;
    uint32_t hasMicrophone;
    int32_t lastError;
} ScreenshotRecordStats;

typedef HRESULT (__cdecl *ScreenshotVideoFrameCallback)(
    const uint8_t* bgraPixels, int32_t width, int32_t height, int32_t stride,
    int32_t delayCentiseconds, void* context);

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

// Screen recording lifecycle (WGC/DXGI + Media Foundation H.264/AAC + WASAPI).
SCREENSHOT_API HRESULT __cdecl ScreenshotRecordStartV1(
    const ScreenshotRecordConfig* config, const wchar_t* outputPath, void** sessionHandle);
SCREENSHOT_API HRESULT __cdecl ScreenshotRecordSetPausedV1(void* sessionHandle, uint32_t paused);
SCREENSHOT_API HRESULT __cdecl ScreenshotRecordGetStatsV1(void* sessionHandle, ScreenshotRecordStats* stats);
SCREENSHOT_API HRESULT __cdecl ScreenshotRecordStopV1(void* sessionHandle, uint32_t discardOutput);

// Decode an MP4/video file into top-down BGRA32 frames for GIF export.
SCREENSHOT_API HRESULT __cdecl ScreenshotExtractVideoFramesV1(
    const wchar_t* mp4Path, uint32_t targetFps, uint32_t maxWidth,
    ScreenshotVideoFrameCallback callback, void* context, HANDLE cancelEvent);

#ifdef __cplusplus
}
#endif
