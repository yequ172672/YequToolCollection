#include "ScreenRecorder.h"
#include "GpuCapture.h"

#include <d3d11.h>
#include <dxgi1_2.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>

#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <mferror.h>
#include <strmif.h>
#include <codecapi.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <mmreg.h>
#include <ksmedia.h>

#include <atomic>
#include <chrono>
#include <cmath>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace screenshot {
namespace {

constexpr uint32_t AudioSampleRate = 48000;
constexpr uint32_t AudioChannels = 2;
constexpr uint32_t AudioBitsPerSample = 16;
constexpr uint32_t AudioBlockAlign = AudioChannels * (AudioBitsPerSample / 8);
constexpr uint32_t AudioAvgBytesPerSec = AudioSampleRate * AudioBlockAlign;
constexpr uint32_t AudioChunkFrames = 960; // 20 ms at 48 kHz
constexpr int64_t AudioChunkDuration100ns = 200'000;
constexpr int64_t AudioJitterLead100ns = 400'000; // 40 ms jitter cushion to prevent WASAPI underrun clicks
constexpr uint64_t MinAudioFramesForAac = AudioChunkFrames * 2; // 1920 samples (> 1024 AAC frame) so audio track never has 0 duration
constexpr size_t MaxQueuedAudioFloats = AudioSampleRate * AudioChannels / 4; // 250 ms cap to bound clock drift

struct ComInitializer {
    HRESULT status;
    ComInitializer() : status(CoInitializeEx(nullptr, COINIT_MULTITHREADED)) {}
    ~ComInitializer()
    {
        if (SUCCEEDED(status)) CoUninitialize();
    }
    bool Ok() const { return SUCCEEDED(status) || status == RPC_E_CHANGED_MODE; }
};

struct MfInitializer {
    HRESULT status;
    MfInitializer() : status(MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET)) {}
    ~MfInitializer()
    {
        if (SUCCEEDED(status)) MFShutdown();
    }
    bool Ok() const { return SUCCEEDED(status); }
};

void ConvertBgraToNv12(const uint8_t* bgra, int32_t width, int32_t height, int32_t bgraStride, uint8_t* nv12)
{
    uint8_t* yPlane = nv12;
    uint8_t* uvPlane = nv12 + size_t(width) * height;

    for (int32_t y = 0; y < height; y += 2)
    {
        const uint8_t* row0 = bgra + size_t(y) * bgraStride;
        const uint8_t* row1 = bgra + size_t(y + 1) * bgraStride;
        uint8_t* yOut0 = yPlane + size_t(y) * width;
        uint8_t* yOut1 = yPlane + size_t(y + 1) * width;
        uint8_t* uvOut = uvPlane + size_t(y / 2) * width;

        for (int32_t x = 0; x < width; x += 2)
        {
            const uint8_t* p00 = row0 + size_t(x) * 4;
            const uint8_t* p01 = p00 + 4;
            const uint8_t* p10 = row1 + size_t(x) * 4;
            const uint8_t* p11 = p10 + 4;

            const int b00 = p00[0], g00 = p00[1], r00 = p00[2];
            const int b01 = p01[0], g01 = p01[1], r01 = p01[2];
            const int b10 = p10[0], g10 = p10[1], r10 = p10[2];
            const int b11 = p11[0], g11 = p11[1], r11 = p11[2];

            // Studio-range BT.709 conversion for crisp text & color fidelity.
            yOut0[x] = uint8_t(std::clamp(((47 * r00 + 157 * g00 + 16 * b00 + 128) >> 8) + 16, 16, 235));
            yOut0[x + 1] = uint8_t(std::clamp(((47 * r01 + 157 * g01 + 16 * b01 + 128) >> 8) + 16, 16, 235));
            yOut1[x] = uint8_t(std::clamp(((47 * r10 + 157 * g10 + 16 * b10 + 128) >> 8) + 16, 16, 235));
            yOut1[x + 1] = uint8_t(std::clamp(((47 * r11 + 157 * g11 + 16 * b11 + 128) >> 8) + 16, 16, 235));

            const int rAvg = (r00 + r01 + r10 + r11 + 2) >> 2;
            const int gAvg = (g00 + g01 + g10 + g11 + 2) >> 2;
            const int bAvg = (b00 + b01 + b10 + b11 + 2) >> 2;

            const int u = ((-26 * rAvg - 87 * gAvg + 113 * bAvg + 128) >> 8) + 128;
            const int v = ((112 * rAvg - 102 * gAvg - 10 * bAvg + 128) >> 8) + 128;
            uvOut[x] = uint8_t(std::clamp(u, 16, 240));
            uvOut[x + 1] = uint8_t(std::clamp(v, 16, 240));
        }
    }
}

void OverlayCursorOnDib(HDC hdc, RECT region)
{
    CURSORINFO ci{sizeof(ci)};
    if (!GetCursorInfo(&ci) || !(ci.flags & CURSOR_SHOWING) || !ci.hCursor) return;

    ICONINFO iconInfo{};
    int hotX = 0, hotY = 0;
    if (GetIconInfo(ci.hCursor, &iconInfo))
    {
        hotX = int(iconInfo.xHotspot);
        hotY = int(iconInfo.yHotspot);
        if (iconInfo.hbmMask) DeleteObject(iconInfo.hbmMask);
        if (iconInfo.hbmColor) DeleteObject(iconInfo.hbmColor);
    }

    const int x = ci.ptScreenPos.x - hotX - region.left;
    const int y = ci.ptScreenPos.y - hotY - region.top;
    if (x >= -64 && y >= -64 && x < (region.right - region.left) + 64 && y < (region.bottom - region.top) + 64)
    {
        DrawIconEx(hdc, x, y, ci.hCursor, 0, 0, 0, nullptr, DI_NORMAL);
    }
}

class WasapiSource {
public:
    ~WasapiSource()
    {
        if (client_ && started_) client_->Stop();
        if (mixFormat_) CoTaskMemFree(mixFormat_);
    }

    HRESULT Init(bool loopback)
    {
        ComPtr<IMMDeviceEnumerator> enumerator;
        HRESULT hr = CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&enumerator));
        if (FAILED(hr)) return hr;

        ComPtr<IMMDevice> device;
        hr = enumerator->GetDefaultAudioEndpoint(loopback ? eRender : eCapture, eConsole, &device);
        if (FAILED(hr)) return hr;

        hr = device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, reinterpret_cast<void**>(client_.GetAddressOf()));
        if (FAILED(hr)) return hr;

        hr = client_->GetMixFormat(&mixFormat_);
        if (FAILED(hr)) return hr;

        if (!InspectFormat(mixFormat_)) return MF_E_UNSUPPORTED_FORMAT;

        const DWORD flags = loopback ? AUDCLNT_STREAMFLAGS_LOOPBACK : 0;
        hr = client_->Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 10'000'000, 0, mixFormat_, nullptr);
        if (FAILED(hr)) return hr;

        hr = client_->GetService(IID_PPV_ARGS(&capture_));
        if (FAILED(hr)) return hr;

        hr = client_->Start();
        if (FAILED(hr)) return hr;
        started_ = true;
        return S_OK;
    }

    void Drain(bool discard)
    {
        if (!capture_) return;
        UINT32 packetLength = 0;
        while (SUCCEEDED(capture_->GetNextPacketSize(&packetLength)) && packetLength > 0)
        {
            BYTE* data = nullptr;
            UINT32 numFrames = 0;
            DWORD flags = 0;
            HRESULT hr = capture_->GetBuffer(&data, &numFrames, &flags, nullptr, nullptr);
            if (FAILED(hr)) break;

            if (!discard && numFrames > 0)
            {
                if (flags & AUDCLNT_BUFFERFLAGS_SILENT)
                {
                    AppendSilence(numFrames);
                }
                else if (data)
                {
                    AppendFrames(data, numFrames);
                }
            }
            capture_->ReleaseBuffer(numFrames);
        }
    }

    void ClearQueue()
    {
        std::lock_guard lock(mutex_);
        queue_.clear();
        resamplePhase_ = 0.0;
    }

    void PopStereo48k(uint32_t frames, float* outInterleaved, bool addToOutput)
    {
        std::lock_guard lock(mutex_);
        const size_t wanted = size_t(frames) * 2;
        const size_t available = std::min(wanted, queue_.size());
        for (size_t i = 0; i < available; ++i)
        {
            const float sample = queue_.front();
            queue_.pop_front();
            if (addToOutput) outInterleaved[i] += sample;
            else outInterleaved[i] = sample;
        }
        if (!addToOutput)
        {
            for (size_t i = available; i < wanted; ++i) outInterleaved[i] = 0.0f;
        }
    }

private:
    bool InspectFormat(const WAVEFORMATEX* fmt)
    {
        if (!fmt || fmt->nChannels == 0 || fmt->nSamplesPerSec == 0) return false;
        channels_ = fmt->nChannels;
        sampleRate_ = fmt->nSamplesPerSec;
        bitsPerSample_ = fmt->wBitsPerSample;

        if (fmt->wFormatTag == WAVE_FORMAT_IEEE_FLOAT && bitsPerSample_ == 32)
        {
            isFloat_ = true;
            return true;
        }
        if (fmt->wFormatTag == WAVE_FORMAT_PCM && (bitsPerSample_ == 16 || bitsPerSample_ == 24 || bitsPerSample_ == 32))
        {
            isFloat_ = false;
            return true;
        }
        if (fmt->wFormatTag == WAVE_FORMAT_EXTENSIBLE && fmt->cbSize >= 22)
        {
            const auto* ext = reinterpret_cast<const WAVEFORMATEXTENSIBLE*>(fmt);
            if (IsEqualGUID(ext->SubFormat, KSDATAFORMAT_SUBTYPE_IEEE_FLOAT) && bitsPerSample_ == 32)
            {
                isFloat_ = true;
                return true;
            }
            if (IsEqualGUID(ext->SubFormat, KSDATAFORMAT_SUBTYPE_PCM) &&
                (bitsPerSample_ == 16 || bitsPerSample_ == 24 || bitsPerSample_ == 32))
            {
                isFloat_ = false;
                return true;
            }
        }
        return false;
    }

    float ReadSample(const BYTE* ptr) const
    {
        if (isFloat_)
        {
            float v = 0.0f;
            memcpy(&v, ptr, sizeof(v));
            return std::isfinite(v) ? std::clamp(v, -1.0f, 1.0f) : 0.0f;
        }
        if (bitsPerSample_ == 16)
        {
            int16_t v = 0;
            memcpy(&v, ptr, sizeof(v));
            return float(v) / 32768.0f;
        }
        if (bitsPerSample_ == 24)
        {
            int32_t v = (int32_t(ptr[2]) << 24) | (int32_t(ptr[1]) << 16) | (int32_t(ptr[0]) << 8);
            return float(v >> 8) / 8388608.0f;
        }
        int32_t v = 0;
        memcpy(&v, ptr, sizeof(v));
        return float(double(v) / 2147483648.0);
    }

    void AppendSilence(UINT32 inputFrames)
    {
        const uint64_t outFrames = (uint64_t(inputFrames) * AudioSampleRate + sampleRate_ - 1) / sampleRate_;
        std::lock_guard lock(mutex_);
        const size_t samples = size_t(outFrames) * 2;
        for (size_t i = 0; i < samples; ++i) queue_.push_back(0.0f);
        TrimQueueLocked();
    }

    void AppendFrames(const BYTE* data, UINT32 inputFrames)
    {
        const size_t bytesPerSample = bitsPerSample_ / 8;
        const size_t frameStride = size_t(channels_) * bytesPerSample;

        std::vector<float> stereoIn(size_t(inputFrames) * 2);
        for (UINT32 i = 0; i < inputFrames; ++i)
        {
            const BYTE* f = data + size_t(i) * frameStride;
            if (channels_ == 1)
            {
                const float s = ReadSample(f);
                stereoIn[size_t(i) * 2] = s;
                stereoIn[size_t(i) * 2 + 1] = s;
            }
            else
            {
                float l = ReadSample(f);
                float r = ReadSample(f + bytesPerSample);
                if (channels_ >= 6)
                {
                    const float c = ReadSample(f + 2 * bytesPerSample) * 0.707f;
                    l = std::clamp(l + c, -1.0f, 1.0f);
                    r = std::clamp(r + c, -1.0f, 1.0f);
                }
                stereoIn[size_t(i) * 2] = l;
                stereoIn[size_t(i) * 2 + 1] = r;
            }
        }

        std::lock_guard lock(mutex_);
        if (sampleRate_ == AudioSampleRate)
        {
            for (float s : stereoIn) queue_.push_back(s);
        }
        else
        {
            const double step = double(sampleRate_) / AudioSampleRate;
            double pos = resamplePhase_;
            while (pos < double(inputFrames))
            {
                const uint32_t i0 = uint32_t(pos);
                const uint32_t i1 = std::min(i0 + 1, inputFrames - 1);
                const float frac = float(pos - double(i0));
                const float l = stereoIn[size_t(i0) * 2] * (1.0f - frac) + stereoIn[size_t(i1) * 2] * frac;
                const float r = stereoIn[size_t(i0) * 2 + 1] * (1.0f - frac) + stereoIn[size_t(i1) * 2 + 1] * frac;
                queue_.push_back(l);
                queue_.push_back(r);
                pos += step;
            }
            resamplePhase_ = pos - double(inputFrames);
            if (resamplePhase_ < 0.0) resamplePhase_ = 0.0;
        }
        TrimQueueLocked();
    }

    void TrimQueueLocked()
    {
        while (queue_.size() > MaxQueuedAudioFloats)
        {
            queue_.pop_front();
            if (!queue_.empty()) queue_.pop_front();
        }
    }

    ComPtr<IAudioClient> client_;
    ComPtr<IAudioCaptureClient> capture_;
    WAVEFORMATEX* mixFormat_{};
    uint32_t channels_{};
    uint32_t sampleRate_{};
    uint16_t bitsPerSample_{};
    bool isFloat_{};
    bool started_{};
    double resamplePhase_{};
    std::mutex mutex_;
    std::deque<float> queue_;
};

class WgcRegionCapturer {
public:
    bool Init(RECT region, bool captureCursor)
    {
        namespace capture = winrt::Windows::Graphics::Capture;
        namespace dx = winrt::Windows::Graphics::DirectX;

        if (!capture::GraphicsCaptureSession::IsSupported()) return false;

        const POINT center{(region.left + region.right) / 2, (region.top + region.bottom) / 2};
        HMONITOR monitor = MonitorFromPoint(center, MONITOR_DEFAULTTONEAREST);
        if (!monitor) return false;

        MONITORINFO mi{sizeof(mi)};
        if (!GetMonitorInfoW(monitor, &mi)) return false;

        // Require region to reside within a single monitor for direct WGC sub-rect copy.
        if (region.left < mi.rcMonitor.left || region.top < mi.rcMonitor.top ||
            region.right > mi.rcMonitor.right || region.bottom > mi.rcMonitor.bottom)
            return false;

        monitorBounds_ = mi.rcMonitor;
        region_ = region;

        try
        {
            const auto interop = winrt::get_activation_factory<capture::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
            winrt::check_hresult(interop->CreateForMonitor(monitor, winrt::guid_of<capture::GraphicsCaptureItem>(),
                winrt::put_abi(item_)));
            const auto itemSize = item_.Size();
            const LONG monW = monitorBounds_.right - monitorBounds_.left;
            const LONG monH = monitorBounds_.bottom - monitorBounds_.top;
            if (itemSize.Width != monW || itemSize.Height != monH) return false;

            winrt::check_hresult(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION, &device_, nullptr, &context_));
            ComPtr<IDXGIDevice> dxgi;
            winrt::check_hresult(device_.As(&dxgi));
            dx::Direct3D11::IDirect3DDevice graphicsDevice{nullptr};
            winrt::check_hresult(CreateDirect3D11DeviceFromDXGIDevice(dxgi.Get(),
                reinterpret_cast<IInspectable**>(winrt::put_abi(graphicsDevice))));

            const UINT32 width = UINT32(region_.right - region_.left);
            const UINT32 height = UINT32(region_.bottom - region_.top);
            const D3D11_TEXTURE2D_DESC stagingDesc{width, height, 1, 1, DXGI_FORMAT_B8G8R8A8_UNORM, {1, 0},
                D3D11_USAGE_STAGING, 0, D3D11_CPU_ACCESS_READ, 0};
            winrt::check_hresult(device_->CreateTexture2D(&stagingDesc, nullptr, &staging_));

            pool_ = capture::Direct3D11CaptureFramePool::CreateFreeThreaded(
                graphicsDevice, dx::DirectXPixelFormat::B8G8R8A8UIntNormalized, 2, itemSize);
            session_ = pool_.CreateCaptureSession(item_);
            session_.IsCursorCaptureEnabled(captureCursor);
            if constexpr (requires(capture::GraphicsCaptureSession s) { s.IsBorderRequired(false); })
            {
                try { session_.IsBorderRequired(false); }
                catch (...) {}
            }
            session_.StartCapture();
            active_ = true;
            return true;
        }
        catch (...)
        {
            Close();
            return false;
        }
    }

    bool TryGrabLatest(uint8_t* bgraOut, int32_t outStride, bool& gotFrame, bool& fatalError)
    {
        gotFrame = false;
        fatalError = false;
        if (!active_) return false;

        try
        {
            winrt::Windows::Graphics::Capture::Direct3D11CaptureFrame latest{nullptr};
            while (auto next = pool_.TryGetNextFrame())
            {
                if (latest) latest.Close();
                latest = next;
            }
            if (!latest) return true;
            struct FrameCloser {
                winrt::Windows::Graphics::Capture::Direct3D11CaptureFrame& frame;
                ~FrameCloser() { try { if (frame) frame.Close(); } catch (...) {} }
            } closeFrame{latest};

            const auto size = latest.ContentSize();
            if (size.Width != (monitorBounds_.right - monitorBounds_.left) ||
                size.Height != (monitorBounds_.bottom - monitorBounds_.top))
            {
                fatalError = true;
                return false;
            }

            auto surface = latest.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
            ComPtr<ID3D11Texture2D> texture;
            winrt::check_hresult(surface->GetInterface(IID_PPV_ARGS(&texture)));

            const UINT left = UINT(region_.left - monitorBounds_.left);
            const UINT top = UINT(region_.top - monitorBounds_.top);
            const UINT width = UINT(region_.right - region_.left);
            const UINT height = UINT(region_.bottom - region_.top);
            const D3D11_BOX box{left, top, 0, left + width, top + height, 1};
            context_->CopySubresourceRegion(staging_.Get(), 0, 0, 0, 0, texture.Get(), 0, &box);

            D3D11_MAPPED_SUBRESOURCE mapped{};
            winrt::check_hresult(context_->Map(staging_.Get(), 0, D3D11_MAP_READ, 0, &mapped));
            struct Unmap {
                ID3D11DeviceContext* ctx;
                ID3D11Texture2D* tex;
                ~Unmap() { ctx->Unmap(tex, 0); }
            } unmap{context_.Get(), staging_.Get()};

            const size_t rowBytes = size_t(width) * 4;
            const uint8_t* src = static_cast<const uint8_t*>(mapped.pData);
            for (UINT y = 0; y < height; ++y)
            {
                memcpy(bgraOut + size_t(y) * outStride, src + size_t(y) * mapped.RowPitch, rowBytes);
            }
            gotFrame = true;
            return true;
        }
        catch (...)
        {
            fatalError = true;
            return false;
        }
    }

    void Close()
    {
        active_ = false;
        try { if (session_) session_.Close(); } catch (...) {}
        try { if (pool_) pool_.Close(); } catch (...) {}
        session_ = nullptr;
        pool_ = nullptr;
        item_ = nullptr;
        staging_.Reset();
        context_.Reset();
        device_.Reset();
    }

    ~WgcRegionCapturer() { Close(); }

private:
    bool active_{};
    RECT monitorBounds_{};
    RECT region_{};
    ComPtr<ID3D11Device> device_;
    ComPtr<ID3D11DeviceContext> context_;
    ComPtr<ID3D11Texture2D> staging_;
    winrt::Windows::Graphics::Capture::GraphicsCaptureItem item_{nullptr};
    winrt::Windows::Graphics::Capture::Direct3D11CaptureFramePool pool_{nullptr};
    winrt::Windows::Graphics::Capture::GraphicsCaptureSession session_{nullptr};
};

HRESULT CreateSinkWriterForRecording(
    const wchar_t* outputPath,
    int32_t width,
    int32_t height,
    uint32_t fps,
    uint32_t codec,
    uint32_t requestedBitrateBps,
    uint32_t requestedMaxBitrateBps,
    uint32_t requestedQuality,
    bool preferHighProfile,
    bool enableAudio,
    bool hardwareTransforms,
    ComPtr<IMFSinkWriter>& outWriter,
    DWORD& outVideoStream,
    DWORD& outAudioStream)
{
    ComPtr<IMFAttributes> attrs;
    HRESULT hr = MFCreateAttributes(&attrs, 2);
    if (FAILED(hr)) return hr;
    if (hardwareTransforms)
        attrs->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, TRUE);
    attrs->SetUINT32(MF_SINK_WRITER_DISABLE_THROTTLING, TRUE);

    ComPtr<IMFSinkWriter> writer;
    hr = MFCreateSinkWriterFromURL(outputPath, nullptr, attrs.Get(), &writer);
    if (FAILED(hr)) return hr;

    const uint64_t pixelsPerSec = uint64_t(width) * height * fps;
    const uint32_t rawBitrate = requestedBitrateBps != 0
        ? requestedBitrateBps
        : uint32_t(std::clamp<uint64_t>(pixelsPerSec / 7, 10'000'000, 40'000'000));
    const UINT32 bitrate = std::clamp<UINT32>(rawBitrate, 2'000'000, 100'000'000);
    const UINT32 maxBitrate = requestedMaxBitrateBps >= bitrate
        ? std::min<UINT32>(requestedMaxBitrateBps, 150'000'000)
        : std::min<UINT32>(uint32_t(uint64_t(bitrate) * 3 / 2), 150'000'000);
    const UINT32 quality = requestedQuality == 0 ? 90u : std::clamp<UINT32>(requestedQuality, 1u, 100u);

    ComPtr<IMFMediaType> videoOut;
    hr = MFCreateMediaType(&videoOut);
    if (FAILED(hr)) return hr;
    videoOut->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    if (codec == RecordCodecHevc)
    {
        videoOut->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_HEVC);
        videoOut->SetUINT32(MF_MT_MPEG2_PROFILE, 1); // Main 4:2:0 8-bit
    }
    else
    {
        videoOut->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
        videoOut->SetUINT32(MF_MT_MPEG2_PROFILE, preferHighProfile ? eAVEncH264VProfile_High : eAVEncH264VProfile_Main);
    }
    videoOut->SetUINT32(MF_MT_AVG_BITRATE, bitrate);
    videoOut->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    videoOut->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709);
    videoOut->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235);
    videoOut->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709);
    videoOut->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709);
    MFSetAttributeSize(videoOut.Get(), MF_MT_FRAME_SIZE, UINT32(width), UINT32(height));
    MFSetAttributeRatio(videoOut.Get(), MF_MT_FRAME_RATE, fps, 1);
    MFSetAttributeRatio(videoOut.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);

    DWORD videoIdx = 0;
    hr = writer->AddStream(videoOut.Get(), &videoIdx);
    if (FAILED(hr)) return hr;

    // Video input type: NV12 (BT.709)
    ComPtr<IMFMediaType> videoIn;
    hr = MFCreateMediaType(&videoIn);
    if (FAILED(hr)) return hr;
    videoIn->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    videoIn->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
    videoIn->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    videoIn->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709);
    videoIn->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235);
    videoIn->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709);
    videoIn->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709);
    MFSetAttributeSize(videoIn.Get(), MF_MT_FRAME_SIZE, UINT32(width), UINT32(height));
    MFSetAttributeRatio(videoIn.Get(), MF_MT_FRAME_RATE, fps, 1);
    MFSetAttributeRatio(videoIn.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);

    hr = writer->SetInputMediaType(videoIdx, videoIn.Get(), nullptr);
    if (FAILED(hr)) return hr;

    // Best-effort rate control, quality floor, CABAC & GOP configuration.
    ComPtr<ICodecAPI> codecApi;
    if (SUCCEEDED(writer->GetServiceForStream(videoIdx, GUID_NULL, IID_PPV_ARGS(&codecApi))) && codecApi)
    {
        VARIANT v{};
        v.vt = VT_UI4;
        v.ulVal = eAVEncCommonRateControlMode_PeakConstrainedVBR;
        codecApi->SetValue(&CODECAPI_AVEncCommonRateControlMode, &v);

        v.ulVal = bitrate;
        codecApi->SetValue(&CODECAPI_AVEncCommonMeanBitRate, &v);

        v.ulVal = maxBitrate;
        codecApi->SetValue(&CODECAPI_AVEncCommonMaxBitRate, &v);

        v.ulVal = quality;
        codecApi->SetValue(&CODECAPI_AVEncCommonQuality, &v);

        v.ulVal = quality >= 95 ? 85u : (quality >= 85 ? 75u : 60u);
        codecApi->SetValue(&CODECAPI_AVEncCommonQualityVsSpeed, &v);

        v.ulVal = std::max<UINT32>(fps, 30);
        codecApi->SetValue(&CODECAPI_AVEncMPVGOPSize, &v);

        if (codec == RecordCodecH264)
        {
            VARIANT vb{};
            vb.vt = VT_BOOL;
            vb.boolVal = VARIANT_TRUE;
            codecApi->SetValue(&CODECAPI_AVEncH264CABACEnable, &vb);
        }
    }

    DWORD audioIdx = DWORD(-1);
    if (enableAudio)
    {
        ComPtr<IMFMediaType> audioOut;
        hr = MFCreateMediaType(&audioOut);
        if (FAILED(hr)) return hr;
        audioOut->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
        audioOut->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_AAC);
        audioOut->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, AudioBitsPerSample);
        audioOut->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, AudioSampleRate);
        audioOut->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, AudioChannels);
        audioOut->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 24000); // 192 kbps AAC

        hr = writer->AddStream(audioOut.Get(), &audioIdx);
        if (FAILED(hr)) return hr;

        ComPtr<IMFMediaType> audioIn;
        hr = MFCreateMediaType(&audioIn);
        if (FAILED(hr)) return hr;
        audioIn->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
        audioIn->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_PCM);
        audioIn->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, AudioBitsPerSample);
        audioIn->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, AudioSampleRate);
        audioIn->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, AudioChannels);
        audioIn->SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, AudioBlockAlign);
        audioIn->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, AudioAvgBytesPerSec);
        hr = writer->SetInputMediaType(audioIdx, audioIn.Get(), nullptr);
        if (FAILED(hr)) return hr;
    }

    hr = writer->BeginWriting();
    if (FAILED(hr)) return hr;

    outWriter = std::move(writer);
    outVideoStream = videoIdx;
    outAudioStream = audioIdx;
    return S_OK;
}

} // namespace

struct RecordSession {
    ScreenshotRecordConfig config{};
    std::wstring outputPath;
    HANDLE stopEvent{};
    HANDLE readyEvent{};
    HRESULT initStatus{E_FAIL};

    std::atomic<bool> paused{false};
    std::atomic<bool> discardOnStop{false};
    std::atomic<int64_t> activeElapsed100ns{0};
    std::atomic<uint64_t> videoFrames{0};
    std::atomic<bool> hasSystemAudio{false};
    std::atomic<bool> hasMicrophone{false};
    std::atomic<int32_t> lastError{S_OK};
    HRESULT finalizeStatus{S_OK};

    std::thread worker;
    std::mutex writerMutex;
    ComPtr<IMFSinkWriter> writer;
    DWORD videoStreamIndex{};
    DWORD audioStreamIndex{DWORD(-1)};

    ~RecordSession()
    {
        if (stopEvent) CloseHandle(stopEvent);
        if (readyEvent) CloseHandle(readyEvent);
    }

    void Run()
    {
        PerMonitorDpi dpi;
        ComInitializer com;
        MfInitializer mf;
        if (!dpi || !com.Ok() || !mf.Ok())
        {
            initStatus = E_FAIL;
            SetEvent(readyEvent);
            return;
        }

        std::unique_ptr<WasapiSource> sysAudio;
        std::unique_ptr<WasapiSource> micAudio;
        if (config.captureSystemAudio)
        {
            auto candidate = std::make_unique<WasapiSource>();
            if (SUCCEEDED(candidate->Init(true)))
            {
                sysAudio = std::move(candidate);
                hasSystemAudio.store(true);
            }
        }
        if (config.captureMicrophone)
        {
            auto candidate = std::make_unique<WasapiSource>();
            if (SUCCEEDED(candidate->Init(false)))
            {
                micAudio = std::move(candidate);
                hasMicrophone.store(true);
            }
        }

        const bool wantAudioStream = sysAudio || micAudio;
        auto tryOpenWriter = [&](bool enableAudio) -> HRESULT {
            struct Attempt { uint32_t codec; bool highProfile; bool hw; };
            const Attempt hevcPlan[] = {
                {RecordCodecHevc, false, true},
                {RecordCodecHevc, false, false},
                {RecordCodecH264, true, true},
                {RecordCodecH264, false, true},
                {RecordCodecH264, true, false},
                {RecordCodecH264, false, false}
            };
            const Attempt h264Plan[] = {
                {RecordCodecH264, true, true},
                {RecordCodecH264, false, true},
                {RecordCodecH264, true, false},
                {RecordCodecH264, false, false}
            };
            const Attempt* plan = config.codec == RecordCodecHevc ? hevcPlan : h264Plan;
            const size_t count = config.codec == RecordCodecHevc ? std::size(hevcPlan) : std::size(h264Plan);
            HRESULT lastHr = E_FAIL;
            for (size_t i = 0; i < count; ++i)
            {
                writer.Reset();
                audioStreamIndex = DWORD(-1);
                lastHr = CreateSinkWriterForRecording(
                    outputPath.c_str(),
                    config.region.width,
                    config.region.height,
                    config.fps,
                    plan[i].codec,
                    config.bitrateBps,
                    config.maxBitrateBps,
                    config.quality,
                    plan[i].highProfile,
                    enableAudio,
                    plan[i].hw,
                    writer,
                    videoStreamIndex,
                    audioStreamIndex);
                if (SUCCEEDED(lastHr)) return S_OK;
            }
            return lastHr;
        };

        HRESULT hr = tryOpenWriter(wantAudioStream);
        if (FAILED(hr) && wantAudioStream)
        {
            // Retry video-only if AAC audio MFT is unavailable on this Windows SKU.
            sysAudio.reset();
            micAudio.reset();
            hasSystemAudio.store(false);
            hasMicrophone.store(false);
            hr = tryOpenWriter(false);
        }

        if (FAILED(hr))
        {
            if (!outputPath.empty()) DeleteFileW(outputPath.c_str());
            initStatus = hr;
            SetEvent(readyEvent);
            return;
        }

        const RECT rect = Edges(config.region);
        const int32_t width = config.region.width;
        const int32_t height = config.region.height;
        const int32_t stride = width * 4;
        const size_t nv12Size = size_t(width) * height * 3 / 2;
        const int64_t frameDuration = 10'000'000LL / config.fps;

        std::vector<uint8_t> nv12Buffer(nv12Size, 128);
        memset(nv12Buffer.data(), 16, size_t(width) * height);

        WgcRegionCapturer wgc;
        bool useWgc = wgc.Init(rect, config.captureCursor != 0);

        ScreenDc screenDc;
        Dib fallbackDib;
        std::vector<uint8_t> wgcBgra;
        if (useWgc) wgcBgra.resize(size_t(stride) * height);

        auto ensureFallback = [&]() -> bool {
            if (fallbackDib.pixels) return true;
            if (!screenDc.value) return false;
            return SUCCEEDED(fallbackDib.Create(screenDc.value, width, height));
        };

        // Prime initial frame BEFORE signaling readyEvent so StartAsync returns only when capture is live
        // and rapid stops cannot lose the opening frames.
        bool haveValidFrame = false;
        if (useWgc)
        {
            const ULONGLONG waitStart = GetTickCount64();
            while (WaitForSingleObject(stopEvent, 0) == WAIT_TIMEOUT && GetTickCount64() - waitStart < 500)
            {
                bool got = false, fatal = false;
                if (!wgc.TryGrabLatest(wgcBgra.data(), stride, got, fatal) || fatal)
                {
                    useWgc = false;
                    wgc.Close();
                    break;
                }
                if (got)
                {
                    ConvertBgraToNv12(wgcBgra.data(), width, height, stride, nv12Buffer.data());
                    haveValidFrame = true;
                    break;
                }
                Sleep(10);
            }
            if (useWgc && !haveValidFrame)
            {
                useWgc = false;
                wgc.Close();
            }
        }
        if (!useWgc && WaitForSingleObject(stopEvent, 0) == WAIT_TIMEOUT && ensureFallback())
        {
            const Frame dest{rect, fallbackDib.pixels, stride};
            if (SUCCEEDED(CaptureDesktop(dest, CaptureAuto, stopEvent)))
            {
                if (config.captureCursor) OverlayCursorOnDib(fallbackDib.dc, rect);
                ConvertBgraToNv12(fallbackDib.pixels, width, height, stride, nv12Buffer.data());
                haveValidFrame = true;
            }
        }

        // Discard any WASAPI packets buffered during initialization/priming so A/V start aligned.
        if (sysAudio) { sysAudio->Drain(true); sysAudio->ClearQueue(); }
        if (micAudio) { micAudio->Drain(true); micAudio->ClearQueue(); }

        initStatus = S_OK;
        SetEvent(readyEvent);

        uint64_t audioWrittenFrames = 0;
        auto writePcmChunk = [&](const std::vector<int16_t>& pcm16, uint64_t frameOffset) {
            ComPtr<IMFMediaBuffer> buf;
            const DWORD byteLen = DWORD(pcm16.size() * sizeof(int16_t));
            if (SUCCEEDED(MFCreateMemoryBuffer(byteLen, &buf)))
            {
                BYTE* dst = nullptr;
                if (SUCCEEDED(buf->Lock(&dst, nullptr, nullptr)))
                {
                    memcpy(dst, pcm16.data(), byteLen);
                    buf->Unlock();
                    buf->SetCurrentLength(byteLen);

                    ComPtr<IMFSample> sample;
                    if (SUCCEEDED(MFCreateSample(&sample)))
                    {
                        sample->AddBuffer(buf.Get());
                        const int64_t ts = int64_t(frameOffset) * 10'000'000LL / AudioSampleRate;
                        sample->SetSampleTime(ts);
                        sample->SetSampleDuration(AudioChunkDuration100ns);
                        std::lock_guard lock(writerMutex);
                        if (writer)
                        {
                            const HRESULT writeHr = writer->WriteSample(audioStreamIndex, sample.Get());
                            if (FAILED(writeHr))
                            {
                                int32_t expected = S_OK;
                                lastError.compare_exchange_strong(expected, writeHr);
                            }
                        }
                    }
                }
            }
        };

        // Start audio capture/mixer thread if audio stream is active.
        std::thread audioThread;
        if (audioStreamIndex != DWORD(-1) && (sysAudio || micAudio))
        {
            audioThread = std::thread([&]() {
                ComInitializer audioCom;
                std::vector<float> mixed(size_t(AudioChunkFrames) * 2, 0.0f);
                std::vector<int16_t> pcm16(size_t(AudioChunkFrames) * 2, 0);

                auto writeNextChunk = [&]() {
                    bool first = true;
                    if (sysAudio)
                    {
                        sysAudio->PopStereo48k(AudioChunkFrames, mixed.data(), !first);
                        first = false;
                    }
                    if (micAudio)
                    {
                        micAudio->PopStereo48k(AudioChunkFrames, mixed.data(), !first);
                        first = false;
                    }
                    if (first) std::fill(mixed.begin(), mixed.end(), 0.0f);

                    for (size_t i = 0; i < mixed.size(); ++i)
                    {
                        const float clamped = std::clamp(mixed[i], -1.0f, 1.0f);
                        pcm16[i] = int16_t(std::lrint(clamped * 32767.0f));
                    }

                    writePcmChunk(pcm16, audioWrittenFrames);
                    audioWrittenFrames += AudioChunkFrames;
                };

                while (WaitForSingleObject(stopEvent, 10) == WAIT_TIMEOUT)
                {
                    const bool isPaused = paused.load();
                    if (sysAudio) sysAudio->Drain(isPaused);
                    if (micAudio) micAudio->Drain(isPaused);
                    if (isPaused)
                    {
                        if (sysAudio) sysAudio->ClearQueue();
                        if (micAudio) micAudio->ClearQueue();
                        continue;
                    }

                    const int64_t targetElapsed = activeElapsed100ns.load();
                    while ((int64_t(audioWrittenFrames) * 10'000'000LL / AudioSampleRate) + AudioChunkDuration100ns + AudioJitterLead100ns <= targetElapsed)
                    {
                        writeNextChunk();
                    }
                }

                // Flush remaining captured audio up to the final elapsed time when saving.
                if (!discardOnStop.load())
                {
                    const bool isPaused = paused.load();
                    if (sysAudio) sysAudio->Drain(isPaused);
                    if (micAudio) micAudio->Drain(isPaused);
                    const int64_t targetElapsed = activeElapsed100ns.load();
                    int flushed = 0;
                    while (flushed < 30 &&
                           (int64_t(audioWrittenFrames) * 10'000'000LL / AudioSampleRate) + AudioChunkDuration100ns <= targetElapsed)
                    {
                        writeNextChunk();
                        ++flushed;
                    }
                }
            });
        }

        auto writeVideoSample = [&](int64_t sampleTime) {
            ComPtr<IMFMediaBuffer> buf;
            if (SUCCEEDED(MFCreateMemoryBuffer(DWORD(nv12Size), &buf)))
            {
                BYTE* dst = nullptr;
                if (SUCCEEDED(buf->Lock(&dst, nullptr, nullptr)))
                {
                    memcpy(dst, nv12Buffer.data(), nv12Size);
                    buf->Unlock();
                    buf->SetCurrentLength(DWORD(nv12Size));

                    ComPtr<IMFSample> sample;
                    if (SUCCEEDED(MFCreateSample(&sample)))
                    {
                        sample->AddBuffer(buf.Get());
                        sample->SetSampleTime(sampleTime);
                        sample->SetSampleDuration(frameDuration);
                        std::lock_guard lock(writerMutex);
                        if (writer)
                        {
                            const HRESULT writeHr = writer->WriteSample(videoStreamIndex, sample.Get());
                            if (FAILED(writeHr))
                            {
                                int32_t expected = S_OK;
                                lastError.compare_exchange_strong(expected, writeHr);
                            }
                            else
                            {
                                videoFrames.fetch_add(1);
                            }
                        }
                    }
                }
            }
        };

        auto lastWall = std::chrono::steady_clock::now();
        int64_t nextFrameTime100ns = 0;
        int64_t lastVideoSampleTime100ns = -1;
        bool wasPaused = false;

        while (WaitForSingleObject(stopEvent, 0) == WAIT_TIMEOUT)
        {
            if (paused.load())
            {
                wasPaused = true;
                if (useWgc)
                {
                    bool got = false, fatal = false;
                    if (!wgc.TryGrabLatest(wgcBgra.data(), stride, got, fatal) || fatal)
                    {
                        useWgc = false;
                        wgc.Close();
                    }
                }
                WaitForSingleObject(stopEvent, 15);
                lastWall = std::chrono::steady_clock::now();
                continue;
            }

            const auto now = std::chrono::steady_clock::now();
            if (wasPaused)
            {
                // Re-anchor wall clock after pause so pause sleep duration never injects a frame jump.
                wasPaused = false;
                lastWall = now;
                continue;
            }

            const int64_t delta100ns = std::chrono::duration_cast<std::chrono::nanoseconds>(now - lastWall).count() / 100;
            lastWall = now;

            const int64_t currentElapsed = activeElapsed100ns.fetch_add(delta100ns) + delta100ns;
            if (currentElapsed < nextFrameTime100ns)
            {
                const int64_t waitMs = std::max<int64_t>(1, (nextFrameTime100ns - currentElapsed) / 10'000);
                WaitForSingleObject(stopEvent, DWORD(std::min<int64_t>(waitMs, 15)));
                continue;
            }

            if (useWgc)
            {
                bool got = false, fatal = false;
                if (!wgc.TryGrabLatest(wgcBgra.data(), stride, got, fatal) || fatal)
                {
                    useWgc = false;
                    wgc.Close();
                }
                else if (got)
                {
                    ConvertBgraToNv12(wgcBgra.data(), width, height, stride, nv12Buffer.data());
                    haveValidFrame = true;
                }
            }

            if (!useWgc)
            {
                if (ensureFallback())
                {
                    const Frame dest{rect, fallbackDib.pixels, stride};
                    if (SUCCEEDED(CaptureDesktop(dest, CaptureAuto, stopEvent)))
                    {
                        if (config.captureCursor) OverlayCursorOnDib(fallbackDib.dc, rect);
                        ConvertBgraToNv12(fallbackDib.pixels, width, height, stride, nv12Buffer.data());
                        haveValidFrame = true;
                    }
                }
            }

            if (haveValidFrame)
            {
                if (currentElapsed - nextFrameTime100ns > frameDuration)
                    nextFrameTime100ns = currentElapsed;

                int64_t sampleTime = nextFrameTime100ns;
                if (lastVideoSampleTime100ns >= 0 && sampleTime <= lastVideoSampleTime100ns)
                    sampleTime = lastVideoSampleTime100ns + 1;

                const uint64_t prevCount = videoFrames.load();
                writeVideoSample(sampleTime);
                if (videoFrames.load() > prevCount)
                    lastVideoSampleTime100ns = sampleTime;

                nextFrameTime100ns = sampleTime + frameDuration;
            }
            else
            {
                nextFrameTime100ns += frameDuration;
            }
        }

        if (audioThread.joinable()) audioThread.join();
        wgc.Close();
        micAudio.reset();
        sysAudio.reset();

        // If stop arrived immediately after priming before the loop wrote frame 0, flush the primed frame.
        const bool discard = discardOnStop.load();
        if (!discard && haveValidFrame && videoFrames.load() == 0)
        {
            writeVideoSample(0);
        }

        // Ensure an active audio stream has enough samples (> 1024-sample AAC frame) so the audio track
        // never finalizes with a degenerate 0-duration sample, and finalize BEFORE MFShutdown().
        if (!discard && videoFrames.load() > 0 && audioStreamIndex != DWORD(-1))
        {
            while (audioWrittenFrames < MinAudioFramesForAac)
            {
                std::vector<int16_t> silence(size_t(AudioChunkFrames) * 2, 0);
                writePcmChunk(silence, audioWrittenFrames);
                audioWrittenFrames += AudioChunkFrames;
            }
        }

        HRESULT finHr = S_OK;
        {
            std::lock_guard lock(writerMutex);
            if (writer)
            {
                if (!discard && videoFrames.load() > 0)
                {
                    finHr = writer->Finalize();
                }
                writer.Reset();
            }
        }
        finalizeStatus = finHr;
    }
};

HRESULT StartRecordSession(const ScreenshotRecordConfig& config, const wchar_t* outputPath, RecordSession** outSession)
{
    if (!outputPath || !*outputPath || !outSession) return E_POINTER;
    if (!ValidRect(config.region) || (config.region.width & 1) != 0 || (config.region.height & 1) != 0 ||
        config.region.width < 16 || config.region.height < 16 || config.fps < 10 || config.fps > 60 ||
        config.codec > RecordCodecHevc)
        return E_INVALIDARG;

    auto session = std::make_unique<RecordSession>();
    session->config = config;
    session->outputPath = outputPath;
    session->stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    session->readyEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!session->stopEvent || !session->readyEvent)
        return LastErrorOr();

    session->worker = std::thread([s = session.get()]() { s->Run(); });
    WaitForSingleObject(session->readyEvent, INFINITE);

    if (FAILED(session->initStatus))
    {
        const HRESULT hr = session->initStatus;
        SetEvent(session->stopEvent);
        if (session->worker.joinable()) session->worker.join();
        return hr;
    }

    *outSession = session.release();
    return S_OK;
}

HRESULT SetRecordSessionPaused(RecordSession* session, bool paused)
{
    if (!session) return E_INVALIDARG;
    session->paused.store(paused);
    return S_OK;
}

HRESULT GetRecordSessionStats(RecordSession* session, ScreenshotRecordStats* stats)
{
    if (!session || !stats) return E_INVALIDARG;
    stats->elapsed100ns = session->activeElapsed100ns.load();
    stats->videoFrames = session->videoFrames.load();
    stats->isPaused = session->paused.load() ? 1u : 0u;
    stats->hasSystemAudio = session->hasSystemAudio.load() ? 1u : 0u;
    stats->hasMicrophone = session->hasMicrophone.load() ? 1u : 0u;
    stats->lastError = session->lastError.load();
    return S_OK;
}

HRESULT StopRecordSession(RecordSession* session, bool discardOutput)
{
    if (!session) return E_INVALIDARG;
    std::unique_ptr<RecordSession> owned(session);

    owned->discardOnStop.store(discardOutput);
    SetEvent(owned->stopEvent);
    if (owned->worker.joinable()) owned->worker.join();

    HRESULT hr = owned->finalizeStatus;
    if (SUCCEEDED(hr) && !discardOutput)
    {
        const int32_t writeErr = owned->lastError.load();
        if (FAILED(writeErr))
            hr = writeErr;
        else if (owned->videoFrames.load() == 0)
            hr = HRESULT_FROM_WIN32(ERROR_NO_DATA);
    }

    if ((discardOutput || FAILED(hr)) && !owned->outputPath.empty())
    {
        DeleteFileW(owned->outputPath.c_str());
    }
    return hr;
}

HRESULT ExtractVideoFrames(
    const wchar_t* mp4Path,
    uint32_t targetFps,
    uint32_t maxWidth,
    ScreenshotVideoFrameCallback callback,
    void* context,
    HANDLE cancelEvent)
{
    if (!mp4Path || !*mp4Path || !callback) return E_POINTER;
    if (targetFps == 0 || targetFps > 60) return E_INVALIDARG;

    ComInitializer com;
    MfInitializer mf;
    if (!com.Ok() || !mf.Ok()) return E_FAIL;

    ComPtr<IMFAttributes> attrs;
    HRESULT hr = MFCreateAttributes(&attrs, 1);
    if (FAILED(hr)) return hr;
    attrs->SetUINT32(MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, TRUE);

    ComPtr<IMFSourceReader> reader;
    hr = MFCreateSourceReaderFromURL(mp4Path, attrs.Get(), &reader);
    if (FAILED(hr)) return hr;

    ComPtr<IMFMediaType> outputType;
    hr = MFCreateMediaType(&outputType);
    if (FAILED(hr)) return hr;
    outputType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    outputType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_RGB32);
    hr = reader->SetCurrentMediaType(DWORD(MF_SOURCE_READER_FIRST_VIDEO_STREAM), nullptr, outputType.Get());
    if (FAILED(hr)) return hr;

    ComPtr<IMFMediaType> currentType;
    hr = reader->GetCurrentMediaType(DWORD(MF_SOURCE_READER_FIRST_VIDEO_STREAM), &currentType);
    if (FAILED(hr)) return hr;

    UINT32 srcWidth = 0, srcHeight = 0;
    hr = MFGetAttributeSize(currentType.Get(), MF_MT_FRAME_SIZE, &srcWidth, &srcHeight);
    if (FAILED(hr) || srcWidth == 0 || srcHeight == 0) return FAILED(hr) ? hr : E_FAIL;

    INT32 defaultStride = int32_t(srcWidth) * 4;
    UINT32 strideAttr = 0;
    if (SUCCEEDED(currentType->GetUINT32(MF_MT_DEFAULT_STRIDE, &strideAttr)))
    {
        defaultStride = static_cast<INT32>(strideAttr);
    }
    const bool bottomUp = defaultStride < 0;
    const size_t absSrcStride = size_t(std::abs(defaultStride));

    const int32_t outWidth = (maxWidth > 0 && srcWidth > maxWidth) ? int32_t(maxWidth) : int32_t(srcWidth);
    const int32_t outHeight = (outWidth == int32_t(srcWidth))
        ? int32_t(srcHeight)
        : std::max<int32_t>(1, int32_t(std::llround(double(srcHeight) * outWidth / srcWidth)));
    const int32_t outStride = outWidth * 4;
    std::vector<uint8_t> outBuffer(size_t(outStride) * outHeight);

    const int64_t interval100ns = 10'000'000LL / targetFps;
    const int32_t delayCentiseconds = std::max<int32_t>(2, int32_t(std::llround(100.0 / targetFps)));
    bool hasFirst = false;
    int64_t nextTargetTs = 0;

    for (;;)
    {
        if (cancelEvent)
        {
            const HRESULT cancelHr = CheckEvent(cancelEvent);
            if (FAILED(cancelHr)) return cancelHr;
        }

        DWORD streamFlags = 0;
        LONGLONG timestamp = 0;
        ComPtr<IMFSample> sample;
        hr = reader->ReadSample(DWORD(MF_SOURCE_READER_FIRST_VIDEO_STREAM), 0, nullptr, &streamFlags, &timestamp, &sample);
        if (FAILED(hr)) return hr;
        if (streamFlags & MF_SOURCE_READERF_ENDOFSTREAM) break;
        if (!sample) continue;

        if (hasFirst && timestamp + (interval100ns / 4) < nextTargetTs)
            continue;

        ComPtr<IMFMediaBuffer> buffer;
        hr = sample->ConvertToContiguousBuffer(&buffer);
        if (FAILED(hr)) return hr;

        BYTE* raw = nullptr;
        DWORD rawSize = 0;
        hr = buffer->Lock(&raw, nullptr, &rawSize);
        if (FAILED(hr)) return hr;

        struct Unlock {
            IMFMediaBuffer* b;
            ~Unlock() { b->Unlock(); }
        } unlock{buffer.Get()};

        if (rawSize < absSrcStride * srcHeight) continue;

        if (outWidth == int32_t(srcWidth) && outHeight == int32_t(srcHeight))
        {
            for (int32_t y = 0; y < outHeight; ++y)
            {
                const int32_t sy = bottomUp ? (int32_t(srcHeight) - 1 - y) : y;
                const uint8_t* srcRow = raw + size_t(sy) * absSrcStride;
                uint8_t* dstRow = outBuffer.data() + size_t(y) * outStride;
                memcpy(dstRow, srcRow, size_t(outStride));
                for (int32_t x = 0; x < outWidth; ++x) dstRow[size_t(x) * 4 + 3] = 255;
            }
        }
        else
        {
            for (int32_t y = 0; y < outHeight; ++y)
            {
                const double fyPos = (y + 0.5) * srcHeight / outHeight - 0.5;
                const int32_t y0 = std::clamp(int32_t(std::floor(fyPos)), 0, int32_t(srcHeight) - 1);
                const int32_t y1 = std::clamp(y0 + 1, 0, int32_t(srcHeight) - 1);
                const double fy = std::clamp(fyPos - y0, 0.0, 1.0);

                const int32_t sy0 = bottomUp ? (int32_t(srcHeight) - 1 - y0) : y0;
                const int32_t sy1 = bottomUp ? (int32_t(srcHeight) - 1 - y1) : y1;
                const uint8_t* src0 = raw + size_t(sy0) * absSrcStride;
                const uint8_t* src1 = raw + size_t(sy1) * absSrcStride;
                uint8_t* dstRow = outBuffer.data() + size_t(y) * outStride;

                for (int32_t x = 0; x < outWidth; ++x)
                {
                    const double fxPos = (x + 0.5) * srcWidth / outWidth - 0.5;
                    const int32_t x0 = std::clamp(int32_t(std::floor(fxPos)), 0, int32_t(srcWidth) - 1);
                    const int32_t x1 = std::clamp(x0 + 1, 0, int32_t(srcWidth) - 1);
                    const double fx = std::clamp(fxPos - x0, 0.0, 1.0);

                    const uint8_t* p00 = src0 + size_t(x0) * 4;
                    const uint8_t* p10 = src0 + size_t(x1) * 4;
                    const uint8_t* p01 = src1 + size_t(x0) * 4;
                    const uint8_t* p11 = src1 + size_t(x1) * 4;

                    uint8_t* dst = dstRow + size_t(x) * 4;
                    for (int c = 0; c < 3; ++c)
                    {
                        const double top = p00[c] * (1.0 - fx) + p10[c] * fx;
                        const double bot = p01[c] * (1.0 - fx) + p11[c] * fx;
                        dst[c] = uint8_t(std::clamp(int(std::llround(top * (1.0 - fy) + bot * fy)), 0, 255));
                    }
                    dst[3] = 255;
                }
            }
        }

        hr = callback(outBuffer.data(), outWidth, outHeight, outStride, delayCentiseconds, context);
        if (FAILED(hr)) return hr;

        hasFirst = true;
        nextTargetTs = timestamp + interval100ns;
    }

    return S_OK;
}

} // namespace screenshot
