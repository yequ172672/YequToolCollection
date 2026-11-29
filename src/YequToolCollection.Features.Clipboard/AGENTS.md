# Clipboard feature

- `Core/` owns clipboard content, capture policy and the paste queue. `Infrastructure/` owns the Tier SQLite profile, attachments, sync, LAN sharing and the clipboard worker STA. `App/` owns the clipboard settings page and popup UI.
- `ClipboardModule` gets notifications, hotkeys, keyboard arbitration, foreground tracking and presentation from the Host. Keep the worker HWND dedicated to clipboard ownership. Create history UI from the history activation path.
- The feature opens its own subdirectory of the Host profile. Automatic legacy imports merge read-only snapshots into the default Host clipboard profile and record completion in the destination database. Restore Tier data through a snapshot into a separate directory. Use disposable profiles in automated tests.
- Build the feature project directly and run `tests/YequToolCollection.Clipboard.Tests/YequToolCollection.Clipboard.Tests.csproj` from the repository root.
