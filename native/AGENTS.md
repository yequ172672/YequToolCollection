# Start Menu native projects

- `TileStart.ShellHook` handles Explorer Start button gestures and uses the Start Menu module's session-scoped pipe and 75 ms two-way acknowledgement.
- `TileStart.Injector` watches the host and the interactive Explorer shell. Keep the executable and hook DLL together in `StartMenu/native` in the managed build output.
- `Build-StartMenuNative.ps1` builds both x64 projects with Visual Studio 2022 C++ build tools and the Windows SDK. The Start Menu project invokes it during a Windows build.
- Preserve Apache-2.0 attribution and modification notices. The corresponding license and NOTICE are in `src/YequToolCollection.Features.StartMenu`.