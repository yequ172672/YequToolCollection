#include "CaptureInternal.h"
#include "GpuCapture.h"

#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>

namespace screenshot {
HRESULT CopyTexture(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Texture2D* source,
    RECT monitor, DXGI_MODE_ROTATION rotation, RECT area, Frame destination, HANDLE cancelEvent)
{
    const LONG width = monitor.right - monitor.left;
    const LONG height = monitor.bottom - monitor.top;
    const auto toSource = [&](LONG x, LONG y) -> POINT {
        x -= monitor.left;
        y -= monitor.top;
        switch (rotation) {
        case DXGI_MODE_ROTATION_ROTATE90: return {y, width - 1 - x};
        case DXGI_MODE_ROTATION_ROTATE180: return {width - 1 - x, height - 1 - y};
        case DXGI_MODE_ROTATION_ROTATE270: return {height - 1 - y, x};
        default: return {x, y};
        }
    };
    const POINT first = toSource(area.left, area.top);
    const POINT last = toSource(area.right - 1, area.bottom - 1);
    const auto left = UINT(std::min(first.x, last.x));
    const auto top = UINT(std::min(first.y, last.y));
    const auto right = UINT(std::max(first.x, last.x)) + 1;
    const auto bottom = UINT(std::max(first.y, last.y)) + 1;
    const D3D11_BOX box{left, top, 0, right, bottom, 1};

    D3D11_TEXTURE2D_DESC desc{};
    source->GetDesc(&desc);
    if (desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM || right > desc.Width || bottom > desc.Height)
        return Retry;

    const D3D11_TEXTURE2D_DESC stagingDesc{right - left, bottom - top, 1, 1, desc.Format, {1, 0},
        D3D11_USAGE_STAGING, 0, D3D11_CPU_ACCESS_READ, 0};
    ComPtr<ID3D11Texture2D> staging;
    HRESULT status = device->CreateTexture2D(&stagingDesc, nullptr, &staging);
    if (FAILED(status)) return status;
    context->CopySubresourceRegion(staging.Get(), 0, 0, 0, 0, source, 0, &box);
    D3D11_MAPPED_SUBRESOURCE mapped{};
    status = context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped);
    if (FAILED(status)) return status;
    struct Unmap {
        ID3D11DeviceContext* context;
        ID3D11Texture2D* staging;
        ~Unmap() { context->Unmap(staging, 0); }
    } unmap{context, staging.Get()};

    const auto* pixels = static_cast<const uint8_t*>(mapped.pData);
    const size_t rowBytes = size_t(area.right - area.left) * 4;
    const bool rotated = rotation >= DXGI_MODE_ROTATION_ROTATE90;
    for (LONG y = area.top; y < area.bottom; ++y) {
        if ((y - area.top) % 128 == 0 && FAILED(status = CheckEvent(cancelEvent))) return status;
        auto* row = destination.At(area.left, y);
        if (!rotated) {
            memcpy(row, pixels + size_t(y - area.top) * mapped.RowPitch, rowBytes);
            continue;
        }
        for (LONG x = area.left; x < area.right; ++x) {
            const POINT sample = toSource(x, y);
            memcpy(row, pixels + size_t(sample.y - top) * mapped.RowPitch + size_t(sample.x - left) * 4, 4);
            row += 4;
        }
    }
    return S_OK;
}

HRESULT CaptureWgcOutput(HMONITOR monitor, RECT monitorBounds, RECT area, Frame destination, HANDLE cancelEvent)
{
    namespace capture = winrt::Windows::Graphics::Capture;
    namespace dx = winrt::Windows::Graphics::DirectX;
    const HRESULT apartment = RoInitialize(RO_INIT_MULTITHREADED);
    if (FAILED(apartment) && apartment != RPC_E_CHANGED_MODE) return apartment;
    struct Apartment {
        HRESULT status;
        ~Apartment() { if (SUCCEEDED(status)) RoUninitialize(); }
    } lifetime{apartment};

    try {
        if (!capture::GraphicsCaptureSession::IsSupported()) return HRESULT_FROM_WIN32(ERROR_NOT_SUPPORTED);
        const auto interop = winrt::get_activation_factory<capture::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
        capture::GraphicsCaptureItem item{nullptr};
        winrt::check_hresult(interop->CreateForMonitor(monitor, winrt::guid_of<capture::GraphicsCaptureItem>(),
            winrt::put_abi(item)));
        const auto size = item.Size();
        const auto expected = Extent(monitorBounds);
        if (size.Width != expected.width || size.Height != expected.height) return Retry;

        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> context;
        winrt::check_hresult(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, &context));
        ComPtr<IDXGIDevice> dxgi;
        winrt::check_hresult(device.As(&dxgi));
        dx::Direct3D11::IDirect3DDevice graphicsDevice{nullptr};
        winrt::check_hresult(CreateDirect3D11DeviceFromDXGIDevice(dxgi.Get(),
            reinterpret_cast<IInspectable**>(winrt::put_abi(graphicsDevice))));

        const auto pool = capture::Direct3D11CaptureFramePool::CreateFreeThreaded(
            graphicsDevice, dx::DirectXPixelFormat::B8G8R8A8UIntNormalized, 1, size);
        const auto session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled(false);
        session.StartCapture();
        const ULONGLONG started = GetTickCount64();
        do {
            const HRESULT status = CheckEvent(cancelEvent, 10);
            if (FAILED(status)) return status;
            const auto frame = pool.TryGetNextFrame();
            if (!frame) continue;
            const auto actual = frame.ContentSize();
            if (actual.Width != size.Width || actual.Height != size.Height) return Retry;
            auto surface = frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
            ComPtr<ID3D11Texture2D> texture;
            winrt::check_hresult(surface->GetInterface(IID_PPV_ARGS(&texture)));
            return CopyTexture(device.Get(), context.Get(), texture.Get(), monitorBounds,
                DXGI_MODE_ROTATION_IDENTITY, area, destination, cancelEvent);
        } while (GetTickCount64() - started < 800);
        return HRESULT_FROM_WIN32(WAIT_TIMEOUT);
    } catch (const winrt::hresult_error& error) {
        return error.code();
    }
}
}
