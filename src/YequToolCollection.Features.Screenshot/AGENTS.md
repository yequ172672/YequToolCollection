# Screenshot module

Follow [the architecture decision](../../docs/TECH_SELECTION.md). Keep the .NET 10 feature and its tests independent of WPF, WinForms, WinUI and the legacy Contracts assembly. The versioned Windows TFM supplies WinRT projections. UIHost owns Runner hotkey leases, tray actions, the WinUI settings page, foreground translation and PNG export.

| Owner | Paths | Responsibility |
| --- | --- | --- |
| Implementer-Native | `native/`, `Capture/` | x64 DXGI Desktop Duplication, WGC and GDI+ fallback, multi-monitor composition, Win32 per-monitor-DPI selector and Direct2D rendering. Implement window/UI-element snap, magnification and RGB/HEX sampling. Keep the versioned C exports and managed signatures synchronized. |
| Implementer-Core | `Scrolling/` | Align overlapping frames from the native capture bridge, stitch along either axis, and handle duplicates and cancellation. |
| Implementer-Core | `Ocr/`, `Translation/` | Local OCR word/line geometry and ZXing.Net QR decoding. Group text, translate ordered batches with bounded concurrency, and render readable in-place overlays on a copy of the original. Check OCR availability in the unpackaged Host. |
| Implementer-Core | `Annotation/` | Edit document, tools, undo/redo, crop/resize and BGRA32 software rasterization for copy, save and pin. |
| Implementer-Core | `Pin/` | Pin state, history, restore and IPC for pin-window operations. |

`Models/` and `Services/` define the shared managed API. Desktop geometry uses physical virtual-screen pixels with signed origins. OCR, QR, annotations and translated boxes use image-local pixels. A BGRA image owns its array, has top-down rows, straight alpha and a byte stride. Copy before changing a published image. Keep persisted settings and pin data below the Host profile's `screenshot/` directory. Use disposable profiles in tests.

UIHost samples the selected viewport until the user finishes scrolling. Windows OCR uses the Windows SDK projections and exposes an availability probe. ZXing.Net decodes QR codes and barcodes. Annotation and translation share the software BGRA compositor and use SkiaSharp with HarfBuzz for glyph shaping and rasterization. UIHost owns the editor, translation client and Windows user-protected API key. The pin manager owns each profile's `pins.json` and lossless image files. UIHost displays and restores the pin windows.

Build the solution on Windows with the .NET 10 SDK, VS 2022 x64 C++ tools and the Windows SDK. The feature project builds and copies `Screenshot/native/Screenshot.Native.dll` to output and publish. The v1 ABI borrows caller buffers and a cancellation event for synchronous calls. The native screen capture service runs interactive selection on a dedicated worker and crops the same frozen frame that the overlay displayed. Automatic capture falls back from DXGI to BitBlt per display. Explicit WGC capture uses the Windows capture indicator.

Snow Shot references under `snow_shot/src/presentation/` include `selector/`, `capture/screenshotscrollingpipeline.cpp`, `services/screenshotcolorpickercontroller.cpp`, `pinned/`, `ocr/` and `selection/`. See also `snow_shot/src/app/translationservice.cpp` and `snow_draw_engine_qt/src/rendering/snow_canvas_export.cpp`.
