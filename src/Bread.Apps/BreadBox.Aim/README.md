<p align="center">
  <img src="src/Bread.Aim.App/BreadAim.png" width="160" alt="BreadBox Aim" />
</p>

<h1 align="center">BreadBox Aim</h1>

<p align="center">
  <em>AI aim companion for Bread virtual controllers.</em>
</p>

BreadBox Aim captures the game screen, runs an ONNX detection model on each frame and turns the result
into a full virtual Xbox controller state. It has **no mouse or gamepad output of its own**: everything is
sent to the [Bread](https://github.com/atawaji/BreadBox) host over its local named-pipe integration bridge,
and Bread merges the contributed pad state with the physical controller.

The app is a derivative of [Aimmy](https://github.com/Babyhamsta/Aimmy) (by Babyhamsta and MarsQQ) and keeps
its PolyForm Noncommercial 1.0.0 license and attribution.

## How it works

```mermaid
flowchart LR
A[Game on screen] --> C[Screen capture<br/>DXGI / GDI / video]
C --> B[YOLO ONNX model<br/>DirectML / CUDA / CPU]
B --> F[Prediction, tracking & aim engine]
F --> P[BreadOutputPump<br/>full pad frames at 120 Hz]
P -->|named pipe: pad.full + state.read| H[Bread host]
H --> G[Games]
```

- **Output only through Bread.** BreadBox Aim connects to the running Bread host with a fresh per-session
  client id (`breadbox.aim.<random>`) and matching display name, declaring the `pad.full` and `state.read`
  capabilities. Each approved tick sends a complete pad frame (`Pad.*` controls, neutral = 0) - at most 24
  controls per frame, lines up to 8192 bytes, default 120 Hz (clamped 10-240, subject to Bread's 250 msg/s
  host rate cap).
- **Session-scoped approval.** Approvals live in Bread (Integrations), and Bread treats `breadbox.aim` and
  `breadbox.aim.*` clients as session-scoped: persisted grants never auto-approve them, approvals are not written to the
  grant store, and any stale stored grant for that client id is removed on approval. Disconnecting,
  reconnecting, or restarting BreadBox Aim requires a fresh approval in Bread; the 1000 ms lease still
  applies while approved. BreadBox Aim must run at the **same integrity level** as Bread (restart as
  administrator from the top bar if Bread is elevated). Frames are only sent while the integration is
  approved; the bridge reconnects automatically.
- **Aiming** drives the right stick (or the left stick when *Aim stick left* is enabled); physical pad input
  is passed through by Bread's lowest-priority merge. **Triggers** map gamepad buttons, sliders and axes
  1:1 to `Pad.*`; mouse LMB maps to `Pad.RightTrigger` and RMB to `Pad.LeftTrigger`. Keyboard-only trigger
  inputs are ignored. **Rapid fire** and **anti-recoil** pulse the same pad controls through the bridge.
- **Detection & inference:** DXGI Desktop Duplication capture with GDI fallback, dynamic ONNX input sizes,
  multi-class YOLO models with per-class filtering and class target specs, DirectML or CUDA execution
  (CPU fallback), optional FPS cap.
- **Aim:** Kalman / Shalloe / WiseTheFox prediction, sticky target lock, smart aim (smoothing, region,
  class anchors, dynamic offset, tracking, latency compensation) plus the legacy path.
- **Anti-recoil:** OpenCV crosshair-tracking based recoil compensation and recoil pattern recording.
- **OCR:** Tesseract text recognition for trigger conditions, weapon filters and profile switching.
- **UI:** per-page navigation — Home, Aim, Models, Settings, Logs, About — Fluent-styled on .NET 10 / WPF,
  overlays (debug, crosshair, ESP areas, OCR regions), tray icon, 9 UI languages.

## Setup

1. Install the x64 [.NET Runtime 10](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) (or use the
   self-contained release build) and the
   [Visual C++ Redistributable](https://aka.ms/vs/17/release/vc_redist.x64.exe).
2. Download the latest release from the [Releases](https://github.com/atawaji/BreadBox.Aim/releases) page
   and extract it (`Release_<version>.zip` is the DirectML build, `Release_<version>_cuda.zip` the CUDA
   build).
3. Start Bread and open **Integrations**. Start `BreadAim.exe` at the same integrity level as Bread.
4. Approve the BreadBox Aim integration in Bread. The Home page shows the bridge status and lease.
5. Drop your `.onnx` models into the `bin\models` folder next to `BreadAim.exe` and pick one on the
   **Models** page.

## Building

Requirements: .NET SDK 10 (`global.json` pins 10.0.404 or a later feature band).

```powershell
dotnet build BreadBox.Aim.sln -c Release
dotnet test BreadBox.Aim.sln
```

Release builds (both variants) are produced with:

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\build.ps1 -version 1.0.0
```

The script publishes `BreadAim.exe` (self-contained, single file, native libraries alongside it) to
`publish\directml` and `publish\cuda`, zips them as `publish\Release_<version>.zip` and
`publish\Release_<version>_cuda.zip`, and signs the executables if the `SIGN_*` environment variables are set
(see the header of `tools/build.ps1`).

The app icon is generated from `_ASSETS\icon.jpg` with `tools\generate_icon.ps1`.

## Repository layout

| Path | Contents |
| --- | --- |
| `src/Bread.Aim.App` | WPF app (`BreadAim.exe`, root namespace `Bread.Aim`) |
| `src/Bread.Aim.Core` | Bridge state, output pump loop, single-instance guard, constants |
| `src/Bread.Integrations.Protocol`, `src/Bread.Integrations.Client` | Vendored Bread integration client source (do not edit; see `src/Bread.Integrations.VENDORED.md` for the vendoring/sync note) |
| `tests/Bread.Aim.App.Tests`, `tests/Bread.Aim.Core.Tests` | xUnit test suites |
| `tools/` | Build, icon and CUDA helper scripts |

## Models

`models/` and the per-app `bin/` content folders are local data and are not committed. See
[MODELS.md](MODELS.md) for the model layout and naming tips.

## License & credits

BreadBox Aim is **source-available** under the PolyForm Noncommercial License 1.0.0 — see
[LICENSE](LICENSE) and [LicenseInfo.md](LicenseInfo.md). It is a derivative of
[Babyhamsta/Aimmy](https://github.com/Babyhamsta/Aimmy) and builds on Nextended, ONNX Runtime, OpenCvSharp,
Tesseract, WPF-UI and other open-source projects listed in the app's About page.
