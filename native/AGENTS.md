# Native projects

- `TileStart.ShellHook` handles Explorer Start button gestures and uses the Start Menu module's session-scoped pipe and 75 ms two-way acknowledgement.
- `TileStart.Injector` watches the host and the interactive Explorer shell. Keep the executable and hook DLL together in `StartMenu/native` in the managed build output.
- `Build-StartMenuNative.ps1` builds both x64 projects with Visual Studio 2022 C++ build tools and the Windows SDK. The Start Menu test project invokes it for the native watcher test.
- `YequToolCollection.Runner` builds the x64 Win32 launcher. The WinUI distribution puts UIHost under `UI/` and Maintenance under `Maintenance/`. The launcher icon comes from UIHost. Keep the four endpoints compatible with the fixtures and protocol in `src/YequToolCollection.Contracts/protocol/v1`.
- `Build-Native.ps1` shares toolchain discovery across native projects. Pass `-Test` to run the C++ Runner tests against private pipes and shared fixtures.
- Preserve Apache-2.0 attribution and modification notices. The corresponding license and NOTICE are in `src/YequToolCollection.Features.StartMenu`.
