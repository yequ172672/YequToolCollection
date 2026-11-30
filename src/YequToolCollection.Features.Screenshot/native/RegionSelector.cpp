#include "CaptureInternal.h"

#include <array>
#include <d2d1.h>
#include <dwrite.h>
#include <mutex>
#include <windowsx.h>

namespace screenshot {
namespace {
constexpr DWORD SelectorStyle = WS_EX_TOPMOST | WS_EX_TOOLWINDOW;
constexpr wchar_t WindowClass[] = L"YequToolCollection.Screenshot.RegionSelector.V1";
constexpr LONG TileSize = 1024;
constexpr LONG SampleSize = 11;
constexpr HRESULT Busy = HRESULT_FROM_WIN32(ERROR_BUSY);

D2D1_RECT_F FloatRect(RECT rect)
{
    return D2D1::RectF(float(rect.left), float(rect.top), float(rect.right), float(rect.bottom));
}

RECT Shift(RECT rect, LONG dx, LONG dy)
{
    OffsetRect(&rect, dx, dy);
    return rect;
}

struct ColorText {
    wchar_t hex[8]{};
    wchar_t rgb[19]{};

    explicit ColorText(uint32_t color)
    {
        const unsigned r = (color >> 16) & 255, g = (color >> 8) & 255, b = color & 255;
        swprintf_s(hex, L"#%02X%02X%02X", r, g, b);
        swprintf_s(rgb, L"RGB(%u, %u, %u)", r, g, b);
    }
};

struct Loupe {
    RECT bounds{};
    LONG cell{};
};

class Renderer {
public:
    explicit Renderer(FrameView frame) : frame(frame) {}

    HRESULT Initialize(HANDLE cancelEvent);
    HRESULT Present(HDC dc, RECT area) const;
    HRESULT Paint(RECT selection, bool handles, bool hovering, UINT dpi, POINT cursor,
        uint32_t color, Loupe loupe, RECT dirty);
private:
    struct Tile {
        RECT local;
        ComPtr<ID2D1Bitmap> image;
    };
    HRESULT DrawTile(const Tile& tile, RECT selection, bool handles, bool hovering, UINT dpi, uint32_t color, Loupe loupe);
    void DrawLoupe(Loupe loupe, uint32_t color, LONG x, LONG y);

    FrameView frame;
    Dib backBuffer;
    ComPtr<ID2D1DCRenderTarget> target;
    ComPtr<ID2D1SolidColorBrush> brush;
    ComPtr<ID2D1Bitmap> sample;
    ComPtr<IDWriteTextFormat> text;
    std::vector<Tile> tiles;
};

HRESULT Renderer::Initialize(HANDLE cancelEvent)
{
    const auto size = Extent(frame.bounds);
    ScreenDc screen;
    if (!screen.value) return LastErrorOr(ERROR_INVALID_HANDLE);
    HRESULT status = backBuffer.Create(screen.value, size.width, size.height);
    if (FAILED(status)) return status;

    ComPtr<ID2D1Factory> factory;
    status = D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, factory.GetAddressOf());
    if (FAILED(status)) return status;
    const auto format = D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_IGNORE);
    const auto props = D2D1::RenderTargetProperties(D2D1_RENDER_TARGET_TYPE_SOFTWARE, format, 96, 96);
    status = factory->CreateDCRenderTarget(&props, &target);
    if (FAILED(status)) return status;
    status = target->CreateSolidColorBrush(D2D1::ColorF(D2D1::ColorF::White), &brush);
    if (FAILED(status)) return status;
    target->SetAntialiasMode(D2D1_ANTIALIAS_MODE_ALIASED);
    target->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);

    ComPtr<IDWriteFactory> write;
    status = DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory),
        reinterpret_cast<IUnknown**>(write.GetAddressOf()));
    if (FAILED(status)) return status;
    status = write->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_SEMI_BOLD,
        DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, 13, L"", &text);
    if (FAILED(status)) return status;
    text->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP);

    const auto bitmapProps = D2D1::BitmapProperties(format, 96, 96);
    status = target->CreateBitmap(D2D1::SizeU(SampleSize, SampleSize), bitmapProps, &sample);
    if (FAILED(status)) return status;
    // Pack each upload's rows so the final tile never borrows bytes beyond the frame.
    std::vector<uint8_t> upload(size_t(std::min<LONG>(TileSize, size.width)) * std::min<LONG>(TileSize, size.height) * 4);
    for (LONG y = 0; y < size.height; y += TileSize) {
        for (LONG x = 0; x < size.width; x += TileSize) {
            status = CheckEvent(cancelEvent);
            if (FAILED(status)) return status;
            const LONG width = std::min(TileSize, size.width - x);
            const LONG height = std::min(TileSize, size.height - y);
            const UINT stride = UINT(width) * 4;
            for (LONG row = 0; row < height; ++row) {
                memcpy(upload.data() + size_t(row) * stride,
                    frame.At(frame.bounds.left + x, frame.bounds.top + y + row), stride);
            }
            Tile tile{{x, y, x + width, y + height}, {}};
            status = target->CreateBitmap(D2D1::SizeU(width, height),
                upload.data(), stride, bitmapProps, &tile.image);
            if (FAILED(status)) return status;
            tiles.push_back(std::move(tile));
        }
    }
    return S_OK;
}

std::array<POINT, 8> HandlePoints(RECT rect)
{
    const LONG midX = rect.left + (rect.right - rect.left) / 2;
    const LONG midY = rect.top + (rect.bottom - rect.top) / 2;
    return {{{rect.left, rect.top}, {midX, rect.top}, {rect.right, rect.top},
        {rect.right, midY}, {rect.right, rect.bottom}, {midX, rect.bottom},
        {rect.left, rect.bottom}, {rect.left, midY}}};
}

HRESULT Renderer::DrawTile(const Tile& tile, RECT selection, bool handles, bool hovering, UINT dpi,
    uint32_t color, Loupe loupe)
{
    const HRESULT status = target->BindDC(backBuffer.dc, &tile.local);
    if (FAILED(status)) return status;
    const auto imageSize = tile.image->GetSize();
    target->BeginDraw();
    target->SetTransform(D2D1::Matrix3x2F::Identity());
    target->DrawBitmap(tile.image.Get(), D2D1::RectF(0, 0, imageSize.width, imageSize.height),
        1, D2D1_BITMAP_INTERPOLATION_MODE_NEAREST_NEIGHBOR);

    const LONG x = tile.local.left, y = tile.local.top;
    selection = Shift(selection, -x, -y);
    const RECT tileRect{0, 0, LONG(imageSize.width), LONG(imageSize.height)};
    RECT clear{};
    brush->SetColor(D2D1::ColorF(0, 0, 0, 0.55f));
    if (IntersectRect(&clear, &selection, &tileRect)) {
        target->FillRectangle(FloatRect({0, 0, tileRect.right, clear.top}), brush.Get());
        target->FillRectangle(FloatRect({0, clear.bottom, tileRect.right, tileRect.bottom}), brush.Get());
        target->FillRectangle(FloatRect({0, clear.top, clear.left, clear.bottom}), brush.Get());
        target->FillRectangle(FloatRect({clear.right, clear.top, tileRect.right, clear.bottom}), brush.Get());
        // A maximized window or desktop shell can fill the monitor. Keep snap preview visible until a drag starts.
        if (hovering) {
            brush->SetColor(D2D1::ColorF(0, 0, 0, 0.16f));
            target->FillRectangle(FloatRect(clear), brush.Get());
        }
    } else {
        target->FillRectangle(FloatRect(tileRect), brush.Get());
    }

    if (!IsRectEmpty(&selection)) {
        brush->SetColor(D2D1::ColorF(0x62DCFF));
        auto border = FloatRect(selection);
        border.left += 0.5f;
        border.top += 0.5f;
        border.right -= 0.5f;
        border.bottom -= 0.5f;
        if (selection.right - selection.left > 1 && selection.bottom - selection.top > 1)
            target->DrawRectangle(border, brush.Get(), 1);
        if (handles) {
            const LONG radius = MulDiv(4, dpi, 96);
            for (POINT point : HandlePoints(selection)) {
                const RECT marker{point.x - radius, point.y - radius, point.x + radius, point.y + radius};
                brush->SetColor(D2D1::ColorF(0x141B24));
                target->FillRectangle(FloatRect(marker), brush.Get());
                brush->SetColor(D2D1::ColorF(0xF5FBFF));
                target->FillRectangle(FloatRect({marker.left + 1, marker.top + 1, marker.right - 1, marker.bottom - 1}),
                    brush.Get());
            }
        }
    }

    RECT affected{};
    if (IntersectRect(&affected, &loupe.bounds, &tile.local)) DrawLoupe(loupe, color, x, y);
    return target->EndDraw();
}

void Renderer::DrawLoupe(Loupe loupe, uint32_t color, LONG x, LONG y)
{
    const RECT bounds = Shift(loupe.bounds, -x, -y);
    const LONG side = SampleSize * loupe.cell;
    const LONG pad = loupe.cell;
    const LONG left = bounds.left + pad, top = bounds.top + pad;
    brush->SetColor(D2D1::ColorF(0x141B24));
    target->FillRectangle(FloatRect(bounds), brush.Get());
    const auto glass = FloatRect({left, top, left + side, top + side});
    target->DrawBitmap(sample.Get(), glass, 1, D2D1_BITMAP_INTERPOLATION_MODE_NEAREST_NEIGHBOR);

    const LONG markerX = left + SampleSize / 2 * loupe.cell;
    const LONG markerY = top + SampleSize / 2 * loupe.cell;
    const auto marker = FloatRect({markerX, markerY, markerX + loupe.cell, markerY + loupe.cell});
    brush->SetColor(D2D1::ColorF(0x101010));
    target->DrawRectangle(marker, brush.Get(), 3);
    brush->SetColor(D2D1::ColorF(0xFFFFFF));
    target->DrawRectangle(marker, brush.Get(), 1);

    // Scale only the text. The frozen image and selection stay in physical pixels.
    const ColorText label(color);
    const float scale = float(loupe.cell) / 8;
    target->SetTransform(D2D1::Matrix3x2F::Scale(scale, scale) *
        D2D1::Matrix3x2F::Translation(float(left), float(top + side + 3)));
    target->DrawText(label.hex, UINT32(wcslen(label.hex)), text.Get(), D2D1::RectF(0, 0, 150, 18), brush.Get());
    target->DrawText(label.rgb, UINT32(wcslen(label.rgb)), text.Get(), D2D1::RectF(0, 18, 150, 36), brush.Get());
    target->SetTransform(D2D1::Matrix3x2F::Identity());
}

HRESULT Renderer::Paint(RECT selection, bool handles, bool hovering, UINT dpi, POINT cursor, uint32_t color,
    Loupe loupe, RECT dirty)
{
    if (!IsRectEmpty(&loupe.bounds)) {
        std::array<uint8_t, SampleSize * SampleSize * 4> pixels{};
        for (LONG y = 0; y < SampleSize; ++y) {
            for (LONG x = 0; x < SampleSize; ++x) {
                const LONG sx = std::clamp(cursor.x + x - SampleSize / 2, frame.bounds.left, frame.bounds.right - 1);
                const LONG sy = std::clamp(cursor.y + y - SampleSize / 2, frame.bounds.top, frame.bounds.bottom - 1);
                memcpy(pixels.data() + size_t(y * SampleSize + x) * 4, frame.At(sx, sy), 4);
            }
        }
        HRESULT status = sample->CopyFromMemory(nullptr, pixels.data(), SampleSize * 4);
        if (FAILED(status)) return status;
    }
    for (const auto& tile : tiles) {
        RECT affected{};
        if (!IntersectRect(&affected, &tile.local, &dirty)) continue;
        const HRESULT status = DrawTile(tile, selection, handles, hovering, dpi, color, loupe);
        if (FAILED(status)) return status;
    }

    return S_OK;
}

HRESULT Renderer::Present(HDC dc, RECT area) const
{
    return BitBlt(dc, area.left, area.top, area.right - area.left, area.bottom - area.top,
        backBuffer.dc, area.left, area.top, SRCCOPY) ? S_OK : LastErrorOr();
}

enum class SnapMode { Off, Window, Element };
enum class Drag { New, Move, Resize };
constexpr int Left = 1, Top = 2, Right = 4, Bottom = 8;

class Selector {
public:
    Selector(uint32_t flags, FrameView frame, HANDLE cancelEvent)
        : flags(flags), frame(frame), cancelEvent(cancelEvent), renderer(frame),
          snapMode(flags & SelectorElementSnap ? SnapMode::Element :
              flags & SelectorWindowSnap ? SnapMode::Window : SnapMode::Off) {}
    ~Selector() { if (window) DestroyWindow(window); }
    HRESULT Run(ScreenshotSelection& selection);
private:
    static LRESULT CALLBACK WindowProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam);
    LRESULT OnMessage(UINT message, WPARAM wParam, LPARAM lParam);
    void PositionCursor(POINT point);
    void RefreshSnap();
    void StartDrag();
    void UpdateDrag();
    void EndDrag();
    void Confirm();
    void CopyColor() const;
    void CycleSnap();
    HRESULT Paint(bool full);
    RECT Highlight() const;
    uint32_t SampleColor() const;
    int HitHandle() const;
    Loupe PlaceLoupe() const;

    uint32_t flags;
    FrameView frame;
    HANDLE cancelEvent;
    HWND window{};
    Renderer renderer;
    std::vector<ScreenshotSnap> windows;
    SnapMode snapMode;
    POINT cursor{};
    HMONITOR cursorMonitor{};
    RECT monitorBounds{};
    UINT dpi = 96;
    RECT snap{}, region{}, original{};
    RECT paintedSelection{}, paintedLoupe{};
    UINT paintedDpi = 96;
    bool paintedHandles = false;
    POINT anchor{};
    Drag drag = Drag::New;
    int edges{};
    bool dragging = false, moved = false, ready = false, done = false;
    HRESULT result = Cancelled;
    ScreenshotSelection selected{};
};

void Selector::PositionCursor(POINT point)
{
    cursor = {std::clamp(point.x, frame.bounds.left, frame.bounds.right - 1),
        std::clamp(point.y, frame.bounds.top, frame.bounds.bottom - 1)};
    const HMONITOR monitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
    if (monitor == cursorMonitor) return;
    cursorMonitor = monitor;
    MONITORINFO info{sizeof(info)};
    if (GetMonitorInfoW(monitor, &info)) IntersectRect(&monitorBounds, &info.rcMonitor, &frame.bounds);
    if (IsRectEmpty(&monitorBounds)) monitorBounds = frame.bounds;
    dpi = MonitorDpi(monitor);
}

void Selector::RefreshSnap()
{
    snap = {};
    if (snapMode != SnapMode::Off && !(flags & SelectorColorPicker)) {
        const auto hit = Edges(HitTest(windows, cursor, snapMode == SnapMode::Element).region);
        IntersectRect(&snap, &hit, &frame.bounds);
    }
}

void Selector::CycleSnap()
{
    const auto previous = snapMode;
    snapMode = SnapMode::Off;
    if (previous == SnapMode::Off && (flags & SelectorWindowSnap)) snapMode = SnapMode::Window;
    else if (previous != SnapMode::Element && (flags & SelectorElementSnap)) snapMode = SnapMode::Element;
    RefreshSnap();
}

RECT Selector::Highlight() const
{
    if (flags & SelectorColorPicker) return {cursor.x, cursor.y, cursor.x + 1, cursor.y + 1};
    return dragging || !IsRectEmpty(&region) ? region : snap;
}

uint32_t Selector::SampleColor() const
{
    const uint8_t* pixel = frame.At(cursor.x, cursor.y);
    return 0xFF000000u | (uint32_t(pixel[2]) << 16) | (uint32_t(pixel[1]) << 8) | pixel[0];
}

Loupe Selector::PlaceLoupe() const
{
    if (!(flags & (SelectorMagnifier | SelectorColorPicker))) return {};
    const LONG cell = std::max(5, MulDiv(8, dpi, 96));
    const LONG width = 17 * cell, height = 18 * cell;
    const LONG gap = 3 * cell;
    LONG left = cursor.x + gap, top = cursor.y + gap;
    if (left + width > monitorBounds.right) left = cursor.x - gap - width;
    if (top + height > monitorBounds.bottom) top = cursor.y - gap - height;
    left = std::clamp(left, monitorBounds.left, std::max(monitorBounds.left, monitorBounds.right - width));
    top = std::clamp(top, monitorBounds.top, std::max(monitorBounds.top, monitorBounds.bottom - height));
    return {Shift({left, top, left + width, top + height}, -frame.bounds.left, -frame.bounds.top), cell};
}

HRESULT Selector::Paint(bool full)
{
    const RECT bounds = Shift(frame.bounds, -frame.bounds.left, -frame.bounds.top);
    const RECT highlight = Shift(Highlight(), -frame.bounds.left, -frame.bounds.top);
    const bool handles = !(flags & SelectorColorPicker) && !dragging && !IsRectEmpty(&region);
    const Loupe loupe = PlaceLoupe();
    RECT dirty{};
    if (full) {
        dirty = bounds;
    } else {
        if (!EqualRect(&paintedSelection, &highlight) || handles != paintedHandles || dpi != paintedDpi) {
            UnionRect(&dirty, &paintedSelection, &highlight);
            if (!IsRectEmpty(&dirty)) InflateRect(&dirty, MulDiv(6, std::max(dpi, paintedDpi), 96),
                MulDiv(6, std::max(dpi, paintedDpi), 96));
        }
        UnionRect(&dirty, &dirty, &paintedLoupe);
        UnionRect(&dirty, &dirty, &loupe.bounds);
        if (!IntersectRect(&dirty, &dirty, &bounds)) return S_OK;
    }
    paintedSelection = highlight;
    paintedLoupe = loupe.bounds;
    paintedHandles = handles;
    paintedDpi = dpi;
    return renderer.Paint(highlight, handles, !dragging && IsRectEmpty(&region), dpi, cursor, SampleColor(), loupe, dirty);
}

int Selector::HitHandle() const
{
    if (IsRectEmpty(&region)) return 0;
    constexpr int masks[] = {Left | Top, Top, Right | Top, Right,
        Right | Bottom, Bottom, Left | Bottom, Left};
    const LONG radius = MulDiv(7, dpi, 96);
    const auto handles = HandlePoints(region);
    LONG closest = radius * radius * 2 + 1;
    int hit = 0;
    for (size_t i = 0; i < handles.size(); ++i) {
        const LONG dx = std::abs(handles[i].x - cursor.x), dy = std::abs(handles[i].y - cursor.y);
        if (dx > radius || dy > radius) continue;
        const LONG distance = dx * dx + dy * dy;
        if (distance >= closest) continue;
        closest = distance;
        hit = masks[i];
    }
    return hit;
}

void Selector::StartDrag()
{
    anchor = cursor;
    original = region;
    edges = HitHandle();
    drag = edges ? Drag::Resize : PtInRect(&region, cursor) ? Drag::Move : Drag::New;
    dragging = true;
    moved = false;
    SetCapture(window);
}

void Selector::UpdateDrag()
{
    const LONG dx = cursor.x - anchor.x, dy = cursor.y - anchor.y;
    if (!moved && std::abs(dx) < MulDiv(3, dpi, 96) && std::abs(dy) < MulDiv(3, dpi, 96)) return;
    moved = true;
    switch (drag) {
    case Drag::New:
        region = {std::min(anchor.x, cursor.x), std::min(anchor.y, cursor.y),
            std::max(anchor.x, cursor.x) + 1, std::max(anchor.y, cursor.y) + 1};
        break;
    case Drag::Move:
        region = Shift(original, std::clamp(dx, frame.bounds.left - original.left, frame.bounds.right - original.right),
            std::clamp(dy, frame.bounds.top - original.top, frame.bounds.bottom - original.bottom));
        break;
    case Drag::Resize:
        region = original;
        if (edges & Left) region.left = std::clamp(original.left + dx, frame.bounds.left, original.right - 1);
        if (edges & Top) region.top = std::clamp(original.top + dy, frame.bounds.top, original.bottom - 1);
        if (edges & Right) region.right = std::clamp(original.right + dx, original.left + 1, frame.bounds.right);
        if (edges & Bottom) region.bottom = std::clamp(original.bottom + dy, original.top + 1, frame.bounds.bottom);
        break;
    }
}

void Selector::EndDrag()
{
    if (!dragging) return;
    UpdateDrag();
    if (drag == Drag::New && !moved) {
        RefreshSnap();
        region = snap;
    }
    dragging = false;
    ReleaseCapture();
}

void Selector::Confirm()
{
    if (flags & SelectorColorPicker) {
        selected = {SelectionColor, {}, cursor.x, cursor.y, SampleColor()};
    } else {
        const RECT bounds = Highlight();
        if (IsRectEmpty(&bounds)) return;
        selected = {SelectionRegion, Extent(bounds), cursor.x, cursor.y, SampleColor()};
    }
    result = S_OK;
    done = true;
}

void Selector::CopyColor() const
{
    const ColorText color(SampleColor());
    wchar_t label[32]{};
    swprintf_s(label, L"%ls\r\n%ls", color.hex, color.rgb);
    const size_t bytes = (wcslen(label) + 1) * sizeof(wchar_t);
    HGLOBAL memory = GlobalAlloc(GMEM_MOVEABLE, bytes);
    if (!memory) return;
    if (void* destination = GlobalLock(memory)) {
        memcpy(destination, label, bytes);
        GlobalUnlock(memory);
        if (OpenClipboard(window)) {
            if (EmptyClipboard() && SetClipboardData(CF_UNICODETEXT, memory)) memory = nullptr;
            CloseClipboard();
        }
    }
    if (memory) GlobalFree(memory);
}

LRESULT CALLBACK Selector::WindowProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam)
{
    if (message == WM_NCCREATE) {
        const auto* create = reinterpret_cast<const CREATESTRUCTW*>(lParam);
        auto* selector = static_cast<Selector*>(create->lpCreateParams);
        selector->window = window;
        SetWindowLongPtrW(window, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(selector));
    }
    auto* selector = reinterpret_cast<Selector*>(GetWindowLongPtrW(window, GWLP_USERDATA));
    if (!selector) return DefWindowProcW(window, message, wParam, lParam);
    if (message == WM_NCDESTROY) {
        SetWindowLongPtrW(window, GWLP_USERDATA, 0);
        selector->window = nullptr;
        return DefWindowProcW(window, message, wParam, lParam);
    }
    return selector->OnMessage(message, wParam, lParam);
}

LRESULT Selector::OnMessage(UINT message, WPARAM wParam, LPARAM lParam)
{
    switch (message) {
    case WM_CLOSE:
    case WM_DISPLAYCHANGE:
        result = Cancelled;
        done = true;
        return 0;
    case WM_DPICHANGED:
        cursorMonitor = nullptr;
        PositionCursor(cursor);
        InvalidateRect(window, nullptr, FALSE);
        return 0;
    case WM_ERASEBKGND:
        return 1;
    case WM_PAINT: {
        PAINTSTRUCT paint{};
        const HDC dc = BeginPaint(window, &paint);
        if (ready && !done) {
            HRESULT status = Paint(false);
            if (SUCCEEDED(status)) status = renderer.Present(dc, paint.rcPaint);
            if (FAILED(status)) {
                result = status;
                done = true;
            }
        }
        EndPaint(window, &paint);
        return 0;
    }
    case WM_CAPTURECHANGED:
        if (dragging) {
            dragging = false;
            region = original;
            InvalidateRect(window, nullptr, FALSE);
        }
        return 0;
    case WM_KEYDOWN:
        switch (wParam) {
        case VK_ESCAPE: result = Cancelled; done = true; break;
        case VK_RETURN: Confirm(); break;
        case VK_TAB: if (!(lParam & (1LL << 30))) CycleSnap(); break;
        case 'C': if (!(lParam & (1LL << 30))) CopyColor(); break;
        }
        InvalidateRect(window, nullptr, FALSE);
        return 0;
    case WM_MOUSEMOVE:
    case WM_LBUTTONDOWN:
    case WM_LBUTTONUP:
    case WM_LBUTTONDBLCLK: {
        POINT point{frame.bounds.left + GET_X_LPARAM(lParam), frame.bounds.top + GET_Y_LPARAM(lParam)};
        // Win32 mouse messages carry signed 16-bit client coordinates.
        if (frame.bounds.right - frame.bounds.left > SHRT_MAX ||
            frame.bounds.bottom - frame.bounds.top > SHRT_MAX)
            GetCursorPos(&point);
        PositionCursor(point);
        if (!dragging) RefreshSnap();
        if (message == WM_MOUSEMOVE && dragging) UpdateDrag();
        if (message == WM_LBUTTONDOWN && !(flags & SelectorColorPicker)) StartDrag();
        if (message == WM_LBUTTONUP) {
            if (flags & SelectorColorPicker) Confirm();
            else if (dragging) {
                EndDrag();
                if ((flags & SelectorConfirmOnRelease) && !IsRectEmpty(&region)) Confirm();
            }
        }
        if (message == WM_LBUTTONDBLCLK) Confirm();
        InvalidateRect(window, nullptr, FALSE);
        return 0;
    }
    default:
        return DefWindowProcW(window, message, wParam, lParam);
    }
}

HRESULT Selector::Run(ScreenshotSelection& selection)
{
    HMODULE module{};
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
        WindowClass, &module))
        return LastErrorOr();
    const WNDCLASSEXW type{sizeof(type), CS_DBLCLKS, WindowProc, 0, 0, module,
        nullptr, LoadCursorW(nullptr, IDC_CROSS), nullptr, nullptr, WindowClass, nullptr};
    if (!RegisterClassExW(&type)) return LastErrorOr();
    struct ClassLifetime {
        HMODULE module;
        HWND& window;
        ~ClassLifetime()
        {
            if (window) DestroyWindow(window);
            UnregisterClassW(WindowClass, module);
        }
    } registration{module, window};

    if (snapMode != SnapMode::Off) windows = SnapWindows(nullptr);
    const auto area = Extent(frame.bounds);
    if (!CreateWindowExW(SelectorStyle, WindowClass, L"Screenshot selection", WS_POPUP,
        area.x, area.y, area.width, area.height, nullptr, nullptr, module, this))
        return LastErrorOr();
    POINT point{area.x, area.y};
    GetCursorPos(&point);
    PositionCursor(point);
    RefreshSnap();

    HRESULT status = renderer.Initialize(cancelEvent);
    if (FAILED(status)) return status;
    status = CheckEvent(cancelEvent);
    if (FAILED(status)) return status;
    status = Paint(true);
    if (FAILED(status)) return status;
    status = CheckEvent(cancelEvent);
    if (FAILED(status)) return status;
    ready = true;
    ShowWindow(window, SW_SHOW);
    UpdateWindow(window);
    SetForegroundWindow(window);

    while (!done) {
        const DWORD action = MsgWaitForMultipleObjectsEx(1, &cancelEvent, INFINITE, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
        if (action == WAIT_OBJECT_0) return Cancelled;
        if (action != WAIT_OBJECT_0 + 1) return LastErrorOr();
        MSG message{};
        for (int i = 0; i < 64 && !done && PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE); ++i) {
            if (message.message == WM_QUIT) {
                PostQuitMessage(int(message.wParam));
                return Cancelled;
            }
            TranslateMessage(&message);
            DispatchMessageW(&message);
        }
    }
    status = CheckEvent(cancelEvent);
    if (FAILED(status)) return status;
    if (result == S_OK) selection = selected;
    return result;
}
}

HRESULT SelectRegion(uint32_t flags, const FrameView* frozen, ScreenshotSelection& selection, HANDLE cancelEvent)
{
    static std::mutex active;
    const std::unique_lock lock(active, std::try_to_lock);
    if (!lock.owns_lock()) return Busy;

    if (frozen) return Selector(flags, *frozen, cancelEvent).Run(selection);
    const auto desktop = DesktopBounds();
    if (!ValidRect(desktop) || desktop.width > INT_MAX / 4 ||
        !ValidBuffer(desktop, desktop.width * 4, UINT32_MAX))
        return HRESULT_FROM_WIN32(ERROR_INVALID_DATA);
    const int stride = desktop.width * 4;
    std::vector<uint8_t> pixels(size_t(stride) * desktop.height);
    const Frame frame{Edges(desktop), pixels.data(), stride};
    const HRESULT status = CaptureDesktop(frame, CaptureAuto, cancelEvent);
    if (FAILED(status)) return status;
    return Selector(flags, frame, cancelEvent).Run(selection);
}
}
