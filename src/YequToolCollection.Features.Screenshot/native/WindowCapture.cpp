#include "CaptureInternal.h"
#include <array>
#include <atomic>
#include <dwmapi.h>
#include <memory>
#include <mutex>

namespace screenshot {
namespace {
RECT FrameBounds(HWND window, RECT outer)
{
    RECT visible{};
    if (SUCCEEDED(DwmGetWindowAttribute(window, DWMWA_EXTENDED_FRAME_BOUNDS, &visible, sizeof(visible))) &&
        IntersectRect(&visible, &outer, &visible))
        return visible;
    return outer;
}

bool IsCloaked(HWND window)
{
    DWORD cloaked = 0;
    return SUCCEEDED(DwmGetWindowAttribute(window, DWMWA_CLOAKED, &cloaked, sizeof(cloaked))) && cloaked;
}

bool IsVisible(HWND window)
{
    return IsWindowVisible(window) && !IsIconic(window) && !IsCloaked(window);
}

constexpr DWORD PrintTimeoutMs = 1500;
std::mutex printSlotsMutex;
std::array<DWORD, 4> printSlots{};

struct PrintJob {
    HWND window;
    DWORD processId;
    DWORD windowThread;
    RECT bounds;
    RECT outer;
    HMODULE module{};
    std::atomic<bool> abandoned{};
    HRESULT status = E_FAIL;
    std::vector<uint8_t> pixels;
    DWORD* slot{};

    PrintJob(HWND window, DWORD processId, DWORD windowThread, RECT bounds, RECT outer)
        : window(window), processId(processId), windowThread(windowThread), bounds(bounds), outer(outer)
    {
        // Bound the resources held by stalled targets and avoid parallel prints on one UI thread.
        std::lock_guard lock(printSlotsMutex);
        if (std::find(printSlots.begin(), printSlots.end(), windowThread) != printSlots.end()) return;
        const auto free = std::find(printSlots.begin(), printSlots.end(), DWORD{});
        if (free != printSlots.end()) {
            *free = windowThread;
            slot = &*free;
        }
    }

    ~PrintJob()
    {
        if (!slot) return;
        std::lock_guard lock(printSlotsMutex);
        *slot = 0;
    }
};

HRESULT PrintToMemory(PrintJob& job)
{
    if (job.abandoned.load()) return Cancelled;
    // Avoid starting a print when the target cannot service even a simple message.
    DWORD_PTR response{};
    SetLastError(ERROR_SUCCESS);
    if (!SendMessageTimeoutW(job.window, WM_NULL, 0, 0, SMTO_BLOCK | SMTO_ERRORONEXIT, PrintTimeoutMs, &response))
        return LastErrorOr(ERROR_TIMEOUT);
    if (job.abandoned.load()) return Cancelled;

    const auto full = Extent(job.outer);
    const auto visible = Extent(job.bounds);
    Dib print;
    HRESULT status = print.Create(nullptr, full.width, full.height);
    if (FAILED(status)) return status;

    RECT bounds{}, outer{};
    status = WindowBounds(job.window, job.processId, bounds);
    if (FAILED(status)) return status;
    if (GetWindowThreadProcessId(job.window, nullptr) != job.windowThread)
        return HRESULT_FROM_WIN32(ERROR_INVALID_WINDOW_HANDLE);
    if (!GetWindowRect(job.window, &outer) || !EqualRect(&outer, &job.outer) || !EqualRect(&bounds, &job.bounds))
        return Retry;
    if (job.abandoned.load()) return Cancelled;

    // A desktop blit could copy other windows over the target. Only publish HWND-rendered pixels.
    SetLastError(ERROR_SUCCESS);
    if (!PrintWindow(job.window, print.dc, PW_RENDERFULLCONTENT)) return LastErrorOr(ERROR_PARTIAL_COPY);
    GdiFlush();
    if (job.abandoned.load()) return Cancelled;

    const LONG offsetX = bounds.left - outer.left;
    const LONG offsetY = bounds.top - outer.top;
    const size_t rowBytes = size_t(visible.width) * 4;
    job.pixels.resize(rowBytes * visible.height);
    for (LONG y = 0; y < visible.height; ++y) {
        if (job.abandoned.load()) return Cancelled;
        auto* row = job.pixels.data() + size_t(y) * rowBytes;
        const auto* source = print.pixels + (size_t(offsetY + y) * full.width + offsetX) * 4;
        memcpy(row, source, rowBytes);
        for (LONG x = 0; x < visible.width; ++x) row[size_t(x) * 4 + 3] = 255;
    }
    return S_OK;
}

DWORD WINAPI PrintWorker(void* parameter)
{
    HMODULE module{};
    {
        const std::unique_ptr<std::shared_ptr<PrintJob>> owner(static_cast<std::shared_ptr<PrintJob>*>(parameter));
        auto& job = **owner;
        module = job.module;
        job.status = NativeCall([&] { return PrintToMemory(job); });
    }
    FreeLibraryAndExitThread(module, 0);
}

HRESULT WaitForPrint(const std::shared_ptr<PrintJob>& job, HANDLE cancelEvent)
{
    auto argument = std::make_unique<std::shared_ptr<PrintJob>>(job);
    // The worker may stay in PrintWindow after the caller returns. Keep the DLL loaded until it exits.
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
        reinterpret_cast<LPCWSTR>(&PrintWorker), &job->module))
        return LastErrorOr();
    auto* parameter = argument.release();
    const std::unique_ptr<void, decltype(&CloseHandle)> worker(
        CreateThread(nullptr, 0, PrintWorker, parameter, 0, nullptr), CloseHandle);
    if (!worker) {
        const HRESULT status = LastErrorOr();
        delete parameter;
        FreeLibrary(job->module);
        return status;
    }

    // The thread handle becomes signaled after all worker writes. Cancellation wins if both are ready.
    const HANDLE handles[]{cancelEvent, worker.get()};
    const DWORD wait = WaitForMultipleObjects(2, handles, FALSE, PrintTimeoutMs);
    if (wait == WAIT_OBJECT_0 + 1) return job->status;
    const HRESULT waitError = wait == WAIT_FAILED ? LastErrorOr() : E_FAIL;
    job->abandoned.store(true);
    if (wait == WAIT_OBJECT_0) return Cancelled;
    if (wait == WAIT_TIMEOUT) {
        const HRESULT status = CheckEvent(cancelEvent);
        return FAILED(status) ? status : HRESULT_FROM_WIN32(ERROR_TIMEOUT);
    }
    return waitError;
}

RECT ChildBounds(HWND root, POINT cursor, RECT clip)
{
    RECT hit{};
    for (HWND parent = root; parent;) {
        RECT client{};
        if (!GetClientRect(parent, &client)) break;
        POINT point = cursor;
        MapWindowPoints(nullptr, parent, &point, 1);
        if (!PtInRect(&client, point)) break;
        MapWindowPoints(parent, nullptr, reinterpret_cast<POINT*>(&client), 2);

        HWND child = ChildWindowFromPointEx(parent, point, CWP_SKIPINVISIBLE | CWP_SKIPTRANSPARENT);
        if (!child || child == parent) break;
        RECT bounds{};
        if (!GetWindowRect(child, &bounds) || !IntersectRect(&clip, &clip, &client) ||
            !IntersectRect(&clip, &clip, &bounds) || !PtInRect(&clip, cursor))
            break;
        hit = clip;
        parent = child;
    }
    return hit;
}
}

HRESULT WindowBounds(HWND window, DWORD processId, RECT& bounds)
{
    DWORD actualProcess = 0;
    if (!window || !GetWindowThreadProcessId(window, &actualProcess) || actualProcess != processId ||
        !IsVisible(window))
        return HRESULT_FROM_WIN32(ERROR_INVALID_WINDOW_HANDLE);
    RECT outer{};
    if (!GetWindowRect(window, &outer)) return LastErrorOr(ERROR_INVALID_WINDOW_HANDLE);
    bounds = FrameBounds(window, outer);
    return IsRectEmpty(&bounds) ? HRESULT_FROM_WIN32(ERROR_INVALID_WINDOW_HANDLE) : S_OK;
}

HRESULT CaptureWindow(HWND window, DWORD processId, Frame destination, HANDLE cancelEvent)
{
    RECT bounds{};
    HRESULT status = WindowBounds(window, processId, bounds);
    if (FAILED(status)) return status;
    if (!EqualRect(&bounds, &destination.bounds)) return Retry;

    RECT outer{};
    if (!GetWindowRect(window, &outer)) return LastErrorOr(ERROR_INVALID_WINDOW_HANDLE);
    RECT overlap{};
    if (!IntersectRect(&overlap, &outer, &bounds) || !EqualRect(&overlap, &bounds)) return Retry;
    const auto full = Extent(outer);
    const auto visible = Extent(bounds);
    if (!ValidBuffer(full, full.width <= INT_MAX / 4 ? full.width * 4 : 0, UINT32_MAX)) return E_INVALIDARG;

    const DWORD windowThread = GetWindowThreadProcessId(window, nullptr);
    if (!windowThread) return HRESULT_FROM_WIN32(ERROR_INVALID_WINDOW_HANDLE);
    status = CheckEvent(cancelEvent);
    if (FAILED(status)) return status;
    const auto job = std::make_shared<PrintJob>(window, processId, windowThread, bounds, outer);
    if (!job->slot) return HRESULT_FROM_WIN32(ERROR_BUSY);
    status = WaitForPrint(job, cancelEvent);
    if (FAILED(status)) return status;
    status = CheckEvent(cancelEvent);
    if (FAILED(status)) return status;

    RECT current{};
    status = WindowBounds(window, processId, current);
    if (FAILED(status)) return status;
    if (GetWindowThreadProcessId(window, nullptr) != windowThread)
        return HRESULT_FROM_WIN32(ERROR_INVALID_WINDOW_HANDLE);
    RECT currentOuter{};
    if (!EqualRect(&current, &bounds) || !GetWindowRect(window, &currentOuter) || !EqualRect(&currentOuter, &outer))
        return Retry;
    const size_t rowBytes = size_t(visible.width) * 4;
    for (LONG y = 0; y < visible.height; ++y) {
        if (y % 128 == 0 && FAILED(status = CheckEvent(cancelEvent))) return status;
        memcpy(destination.At(bounds.left, bounds.top + y), job->pixels.data() + size_t(y) * rowBytes, rowBytes);
    }
    return CheckEvent(cancelEvent);
}

std::vector<ScreenshotSnap> SnapWindows(HWND excluded)
{
    struct Enumeration {
        HWND excluded;
        HWND shell = GetShellWindow();
        std::vector<ScreenshotSnap> windows;
        bool outOfMemory = false;
    } targets{excluded ? GetAncestor(excluded, GA_ROOT) : nullptr, GetShellWindow(), {}};
    EnumWindows([](HWND window, LPARAM data) -> BOOL {
        auto& targets = *reinterpret_cast<Enumeration*>(data);
        if (window == targets.excluded || window == targets.shell || !IsVisible(window) ||
            (GetWindowLongPtrW(window, GWL_EXSTYLE) & WS_EX_TRANSPARENT))
            return TRUE;
        RECT outer{};
        if (!GetWindowRect(window, &outer)) return TRUE;
        const auto bounds = Extent(FrameBounds(window, outer));
        if (ValidRect(bounds)) {
            try {
                targets.windows.push_back({bounds, window, 0});
            } catch (const std::bad_alloc&) {
                targets.outOfMemory = true;
                return FALSE;
            }
        }
        return TRUE;
    }, reinterpret_cast<LPARAM>(&targets));
    if (targets.outOfMemory) throw std::bad_alloc();
    return targets.windows;
}

ScreenshotSnap HitTest(const std::vector<ScreenshotSnap>& windows, POINT cursor, bool elements)
{
    for (const auto& candidate : windows) {
        const auto bounds = Edges(candidate.region);
        if (!PtInRect(&bounds, cursor) || !IsVisible(candidate.window)) continue;
        if (elements) {
            const RECT child = ChildBounds(candidate.window, cursor, bounds);
            if (!IsRectEmpty(&child) && !EqualRect(&child, &bounds))
                return {Extent(child), candidate.window, 1};
        }
        return candidate;
    }
    return {};
}
}
