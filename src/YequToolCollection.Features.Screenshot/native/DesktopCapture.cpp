#include "CaptureInternal.h"
#include "GpuCapture.h"

namespace screenshot {
namespace {
struct MonitorIntersection {
    HMONITOR monitor;
    RECT bounds;
    RECT intersection;
};

constexpr RECT ClipTo(RECT requested, RECT monitor)
{
    const RECT area{std::max(requested.left, monitor.left), std::max(requested.top, monitor.top),
        std::min(requested.right, monitor.right), std::min(requested.bottom, monitor.bottom)};
    return area.left < area.right && area.top < area.bottom ? area : RECT{};
}

// Verify signed, physical-pixel placement across a synthetic monitor seam on every build.
constexpr RECT CrossSeam{-8, -4, 8, 4};
constexpr RECT LeftOutput = ClipTo(CrossSeam, {-1920, -1080, 0, 0});
constexpr RECT RightOutput = ClipTo(CrossSeam, {0, -5, 2560, 1435});
static_assert(LeftOutput.left == -8 && LeftOutput.top == -4 && LeftOutput.right == 0 && LeftOutput.bottom == 0);
static_assert(RightOutput.left == 0 && RightOutput.top == -4 && RightOutput.right == 8 && RightOutput.bottom == 4);
static_assert(PixelOffset(CrossSeam, 72, RightOutput.left, RightOutput.top) == 32);
static_assert(PixelOffset(CrossSeam, 72, LeftOutput.left, -1) == 216);
static_assert(ClipTo(CrossSeam, {8, -4, 1920, 1080}).right == 0);
static_assert(ValidBuffer({-8, -4, 16, 8}, 72, 576) && !ValidBuffer({-8, -4, 16, 8}, 72, 575));

HRESULT GdiCapture(RECT area, Frame destination)
{
    SetLastError(ERROR_SUCCESS);
    ScreenDc screen;
    if (!screen.value) return LastErrorOr(ERROR_INVALID_HANDLE);
    const auto size = Extent(area);
    Dib dib;
    HRESULT status = dib.Create(screen.value, size.width, size.height);
    if (FAILED(status)) return status;
    const DWORD operation = SRCCOPY | CAPTUREBLT;
    if (!BitBlt(dib.dc, 0, 0, size.width, size.height, screen.value, area.left, area.top, operation)) {
        SetLastError(ERROR_SUCCESS);
        // A restricted desktop can expose a DC handle without allowing screen reads.
        if (!BitBlt(dib.dc, 0, 0, size.width, size.height, screen.value, area.left, area.top, SRCCOPY))
            return LastErrorOr();
    }
    GdiFlush();
    const size_t rowBytes = size_t(size.width) * 4;
    for (LONG y = 0; y < size.height; ++y)
        memcpy(destination.At(area.left, area.top + y), dib.pixels + size_t(y) * rowBytes, rowBytes);
    return S_OK;
}

HRESULT DuplicateOutput(IDXGIAdapter1* adapter, IDXGIOutput* output, const DXGI_OUTPUT_DESC& outputDesc,
    RECT area, Frame destination, HANDLE cancelEvent)
{
    ComPtr<IDXGIOutput1> output1;
    HRESULT status = output->QueryInterface(IID_PPV_ARGS(&output1));
    if (FAILED(status)) return status;

    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    status = D3D11CreateDevice(adapter, D3D_DRIVER_TYPE_UNKNOWN, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
        nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, &context);
    if (FAILED(status)) return status;

    ComPtr<IDXGIOutputDuplication> duplication;
    status = output1->DuplicateOutput(device.Get(), &duplication);
    if (FAILED(status)) return status;

    // Wait in short intervals so an idle output cannot hold up cancellation.
    const ULONGLONG started = GetTickCount64();
    do {
        status = CheckEvent(cancelEvent);
        if (FAILED(status)) return status;
        ComPtr<IDXGIResource> resource;
        DXGI_OUTDUPL_FRAME_INFO info{};
        status = duplication->AcquireNextFrame(20, &info, &resource);
        if (status == DXGI_ERROR_WAIT_TIMEOUT) continue;
        if (FAILED(status)) return status;
        struct FrameRelease {
            IDXGIOutputDuplication* duplication;
            ~FrameRelease() { duplication->ReleaseFrame(); }
        } release{duplication.Get()};

        // A pointer-only update can precede the first real desktop frame.
        if (!info.LastPresentTime.QuadPart) continue;
        ComPtr<ID3D11Texture2D> texture;
        status = resource.As(&texture);
        if (FAILED(status)) return status;
        return CopyTexture(device.Get(), context.Get(), texture.Get(), outputDesc.DesktopCoordinates,
            outputDesc.Rotation, area, destination, cancelEvent);
    } while (GetTickCount64() - started < 160);
    return DXGI_ERROR_WAIT_TIMEOUT;
}

HRESULT DxgiCapture(IDXGIFactory1* factory, const MonitorIntersection& monitor,
    Frame destination, HANDLE cancelEvent)
{
    for (UINT adapterIndex = 0; ; ++adapterIndex) {
        ComPtr<IDXGIAdapter1> adapter;
        HRESULT status = factory->EnumAdapters1(adapterIndex, &adapter);
        if (FAILED(status)) return status;
        for (UINT outputIndex = 0; ; ++outputIndex) {
            ComPtr<IDXGIOutput> output;
            status = adapter->EnumOutputs(outputIndex, &output);
            if (status == DXGI_ERROR_NOT_FOUND) break;
            if (FAILED(status)) return status;
            DXGI_OUTPUT_DESC desc{};
            if (SUCCEEDED(output->GetDesc(&desc)) && desc.AttachedToDesktop && desc.Monitor == monitor.monitor) {
                if (!EqualRect(&desc.DesktopCoordinates, &monitor.bounds)) return Retry;
                return DuplicateOutput(adapter.Get(), output.Get(), desc, monitor.intersection, destination, cancelEvent);
            }
        }
    }
}
}

ScreenshotRect DesktopBounds()
{
    return {GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN),
        GetSystemMetrics(SM_CXVIRTUALSCREEN), GetSystemMetrics(SM_CYVIRTUALSCREEN)};
}

UINT MonitorDpi(HMONITOR monitor)
{
    MONITORINFO info{sizeof(info)};
    if (!GetMonitorInfoW(monitor, &info)) return 96;
    // GetDpiForWindow observes this thread's awareness even in a system-aware host.
    const auto bounds = Extent(info.rcMonitor);
    HWND probe = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, L"STATIC", nullptr, WS_POPUP,
        bounds.x + bounds.width / 2, bounds.y + bounds.height / 2, 1, 1, nullptr, nullptr, nullptr, nullptr);
    if (!probe) return 96;
    const UINT dpi = GetDpiForWindow(probe);
    DestroyWindow(probe);
    return dpi ? dpi : 96;
}

HRESULT CaptureDesktop(Frame destination, ScreenshotBackend backend, HANDLE cancelEvent)
{
    struct Enumeration {
        RECT requested;
        std::vector<MonitorIntersection> monitors;
        bool outOfMemory = false;
    } found{destination.bounds, {}};
    if (!EnumDisplayMonitors(nullptr, nullptr,
        [](HMONITOR monitor, HDC, LPRECT bounds, LPARAM arg) -> BOOL {
            auto& list = *reinterpret_cast<Enumeration*>(arg);
            const RECT area = ClipTo(list.requested, *bounds);
            if (!IsRectEmpty(&area)) {
                try {
                    list.monitors.push_back({monitor, *bounds, area});
                } catch (const std::bad_alloc&) {
                    list.outOfMemory = true;
                    return FALSE;
                }
            }
            return TRUE;
        }, reinterpret_cast<LPARAM>(&found)))
        return found.outOfMemory ? E_OUTOFMEMORY : LastErrorOr();

    const auto requested = Extent(destination.bounds);
    for (LONG y = destination.bounds.top; y < destination.bounds.bottom; ++y)
        memset(destination.At(destination.bounds.left, y), 0, size_t(requested.width) * 4);

    ComPtr<IDXGIFactory1> factory;
    if (!found.monitors.empty() && (backend == CaptureAuto || backend == CaptureDxgi)) {
        const HRESULT status = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
        if (FAILED(status) && backend == CaptureDxgi) return status;
    }

    for (const auto& monitor : found.monitors) {
        HRESULT status = CheckEvent(cancelEvent);
        if (FAILED(status)) return status;
        switch (backend) {
        case CaptureAuto:
            status = factory ? DxgiCapture(factory.Get(), monitor, destination, cancelEvent) : E_FAIL;
            if (FAILED(status) && status != Cancelled) {
                status = CheckEvent(cancelEvent);
                if (SUCCEEDED(status)) status = GdiCapture(monitor.intersection, destination);
            }
            break;
        case CaptureDxgi:
            status = DxgiCapture(factory.Get(), monitor, destination, cancelEvent);
            break;
        case CaptureWgc:
            status = CaptureWgcOutput(monitor.monitor, monitor.bounds, monitor.intersection, destination, cancelEvent);
            break;
        case CaptureGdiPlus:
            status = GdiCapture(monitor.intersection, destination);
            break;
        }
        if (FAILED(status)) return status;
    }

    // Desktop capture is opaque, including black padding in display gaps.
    for (LONG y = destination.bounds.top; y < destination.bounds.bottom; ++y) {
        uint8_t* row = destination.At(destination.bounds.left, y);
        for (LONG x = 0; x < requested.width; ++x) row[size_t(x) * 4 + 3] = 255;
    }
    return CheckEvent(cancelEvent);
}
}
