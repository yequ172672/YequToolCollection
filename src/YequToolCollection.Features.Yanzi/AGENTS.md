# Yanzi

- The net10.0 core owns launcher ranking, menu layouts and the local profile under `<profile>/yanzi/`.
- `WinUI/` owns the module and Windows UI. A shared host supplies a publisher that merges the module's input contribution with its other Runner bindings. Initialize the module on the UI dispatcher.
- WinUI uses shared Presentation resources. For live language updates, observe the host settings window's root language and keep the subscription for the lifetime of that window.
- `ScriptHost/` is the separate local C# and PowerShell worker. It takes one JSON request on stdin and returns one JSON result on stdout. The published UIHost loads the worker from `UI/ScriptHost/`, which also contains its runtime metadata and dependencies.
- Use disposable profiles under the worktree's `.tmp/` for catalog, settings and worker tests.
