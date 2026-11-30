# Runner protocol v1

The duplex byte-mode control endpoint is `YequToolCollection.{SID}.{SessionId}.Control.v1`. Each frame contains a four-byte unsigned little-endian length followed by 1 through 1,048,576 bytes of UTF-8 JSON. Every envelope has `version` (1) and `type`. An optional object `payload` holds the fields defined in `Ipc/`. A request has an `id`, its response has `replyTo`, and a notification has neither. Types and correlation identifiers contain 1 through 128 ASCII letters, digits, dots, hyphens or underscores.

- The supervised child sends `hello` with its role and PID. The Runner checks the pipe client's PID and session and responds with `ok`, its PID and the effective profile directory. The Phase 2 role is `legacyHost`.
- The child may send `input.replace`, `input.snapshot`, `tray.replace`, `foreground.freeze` and `foreground.validate` after `hello`.
- The child sends `ready` after installing its initial input and tray configuration. The Runner replies before delivering queued activations. It sends a correlated `ping` every five seconds and the peer replies `pong`.
- Notifications from the Runner include `activate`, `startmenu.request`, `input.triggered`, `clipboard.changed`, `module.pause` and `shutdown`. A child can send a correlated `shutdown` request to exit the product. Request rejections use `error` with a message.
- A client may reconnect for subsequent requests after a disconnection. The supervised WPF child exits on disconnect so the Runner can restart it with a fresh handshake and configuration.

## Input configuration and mouse holds

- `input.replace` accepts the complete `InputConfiguration` and replies `ok` with the applied `InputSnapshot`. Existing clients can omit both `mouseHold` and `revision`. The optional revision is a non-negative integer through 9,007,199,254,740,991 that the Runner echoes until the next successful replacement. `input.snapshot` requests the same snapshot. It contains `revision` if supplied, `recording`, `mouseHoldEnabled`, and `generation` while waiting for the overlay or tracking its release.
- Register Alt+Space as a normal hotkey with `modifiers: 1` and `virtualKey: 32`. The Runner reports conflicts via `error` and preserves the previous input configuration if any registration in the batch fails.
- Omitting `mouseHold`, passing null, or setting its `enabled` to false disables observation. An enabled configuration defaults to `holdMilliseconds: 350` (range 1–10,000) and `dragThresholdPixels: 8` (range 0–1,024). Moving farther than the threshold on either axis before the gesture opens disqualifies that hold. `excludeFullscreen` defaults to true. `excludedProcesses` lists case-insensitive executable basenames. Recording suspends mouse holds.
- After `ready`, the Runner sends `input.gesture.started` with a positive `generation`, the original `point`, and the eligible foreground `target`. The Runner checks the same target again at the deadline. Screen points are signed physical virtual-desktop coordinates.
- The child sends a correlated `input.gesture.shown` with the generation after the overlay is visible. The Runner sends one `input.gesture.ended` with that generation, a `reason`, and a `point`. `released` carries the physical release position after acknowledgement. `cancelled` covers release before acknowledgement, dismiss, input replacement, or observer overflow. The child may send a correlated `input.gesture.dismiss` with the generation to cancel it. Both requests reply `ok` and ignore stale or duplicate generations. A disconnect clears the input configuration and invalidates the gesture.
- The mouse hook forwards every event through the original hook chain, including the down, move, and up events that form a hold.

## Legacy endpoints

The legacy activation endpoint `YequToolCollection.{SID}.{SessionId}` accepts one PascalCase activation JSON message up to 8 KiB and returns a one-byte acknowledgement. The Start Menu endpoint `YequToolCollection.StartMenu.{SessionId}` accepts `OPEN`, `SHELL_OPEN`, `ADD_APP\n<base64 UTF-8 path>` and `PIN_TILE\n<base64 UTF-8 path>`. A successful `SHELL_OPEN` needs a one-byte client confirmation before dispatch. The 75 ms deadline covers the complete exchange. `TileStart.Host` is a best-effort alias for the two open commands.

## Golden frames

Each `.hex` fixture is a full control frame, including the length prefix. Readers compare the decoded envelope and accept equivalent JSON escaping and property ordering. `gesture-started.hex` uses negative screen coordinates, `gesture-released.hex` captures the release, and `input-replace.hex` and `input-snapshot.hex` show the replacement request and a correlated snapshot reply.
