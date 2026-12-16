#pragma once
#include "CaptureInternal.h"

namespace screenshot {

struct RecordSession;

HRESULT StartRecordSession(const ScreenshotRecordConfig& config, const wchar_t* outputPath, RecordSession** outSession);
HRESULT SetRecordSessionPaused(RecordSession* session, bool paused);
HRESULT GetRecordSessionStats(RecordSession* session, ScreenshotRecordStats* stats);
HRESULT StopRecordSession(RecordSession* session, bool discardOutput);

HRESULT ExtractVideoFrames(
    const wchar_t* mp4Path,
    uint32_t targetFps,
    uint32_t maxWidth,
    ScreenshotVideoFrameCallback callback,
    void* context,
    HANDLE cancelEvent);

} // namespace screenshot
