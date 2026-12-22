# DavBluPC — Project Map

Local Windows desktop automation daemon (`.NET 10` / C# / WPF) exposing 28 MCP Streamable HTTP tools (`http://127.0.0.1:17890/mcp`), UIA3-first control with Win32 `SendInput` fallback, multi-agent animated virtual cursors, global kill-switch (`Ctrl+Alt+Pause`), and a system tray dashboard.

## Module Map

- `src/DavBluPC.Core/` — Platform-agnostic models (`AgentState`, `AgentCursorEffect`, `PointPx`, `RectPx`, `MonitorInfo`, `WindowInfo`, `UiElementNode`, `AuditEvent`), `DavBluPcOptions` (`%LOCALAPPDATA%\DavBluPC\config.json`), interfaces (`IWindowService`, `IUiAutomationService`, `IInputService`, `IScreenCaptureService`, `IAutoStartService`), and services (`AgentRegistry`, `MonitorLocator`, `MonitorGlowTracker`, `SafetyController`, `InputCoordinator`, `ElementRefStore`, `ActionLog`).
- `src/DavBluPC.Windows/` — Native Win32/COM implementations: `WindowsWindowService`, `WindowsUiAutomationService` (COM UIA3 `CUIAutomation8`), `WindowsInputService` (`SendInput`), `HumanActivityMonitor` (`WH_MOUSE_LL` / `WH_KEYBOARD_LL`), `WindowsScreenCaptureService` (GDI / `PrintWindow`), `AutoStartManager`, `Win32Api`.
- `src/DavBluPC.Mcp/` — Kestrel Streamable HTTP server (`DavBluMcpServer`), protocol & loopback/Origin/Bearer security (`McpEndpointHandler`, `McpSecurityMiddleware`, `McpSessionManager`), tool execution (`McpToolRegistry`, `DesktopInput`, and 28 tools across `AgentTools`, `ObservationTools`, `MouseTools`, `KeyboardTools`, `WindowTools`).
- `src/DavBluPC.Overlay/` (`DavBluPC.exe`) — Composition root (`App.xaml.cs`), Per-Monitor DPI v2 click-through virtual-desktop overlay (`Overlay/CursorOverlayWindow.xaml(.cs)`, `Overlay/CursorOverlayCanvas.cs`, `Overlay/CursorVisualState.cs`, `Overlay/MonitorEdgeGlowRenderer.cs`), tray & global hotkey (`Tray/TrayIconController.cs`, `Tray/GlobalHotkeyWindow.cs`), dashboard (`UI/StatusWindow.xaml(.cs)`), and settings helpers (`AutoStartSetting.cs`, `MonitorGlowSetting.cs`).
- `src/DavBluPC.StdioBridge/` (`davblupc-bridge.exe`) — Optional stdio-to-Streamable-HTTP bridge for stdio-only MCP clients.
- `tests/DavBluPC.Tests/` — xUnit suite (`CoreTests.cs`, `McpServerTests.cs`, `Fakes/FakeDesktopServices.cs`). References `Core`, `Mcp`, `Windows` — does **not** reference WPF `Overlay`.
- `scripts/install.ps1` — Publishes self-contained `win-x64` Release binaries (`DavBluPC.exe` + `davblupc-bridge.exe`) to `%LOCALAPPDATA%\DavBluPC\app`.

## Commands

- Build: `dotnet build DavBluPC.slnx -c Release`
- Test: `dotnet test DavBluPC.slnx`
- Run with dashboard: `dotnet run --project src/DavBluPC.Overlay -- --show`
- CLI flags: `--show` (open dashboard), `--minimized` (tray only, default), `--port <port>` (runtime override, never persisted).

## Key Seams & Entrypoints

- Composition root: `src/DavBluPC.Overlay/App.xaml.cs` (`StartAsync`)
- MCP server wiring & prune loop: `src/DavBluPC.Mcp/DavBluMcpServer.cs`
- Tool lifecycle wrapper: `src/DavBluPC.Mcp/Tools/McpToolRegistry.cs` (`SetBusy` / `ActionLog`)
- Shared mouse/keyboard/UIA execution: `src/DavBluPC.Mcp/Tools/MouseTools.cs` (`DesktopInput`)
- Overlay host & canvas: `src/DavBluPC.Overlay/Overlay/CursorOverlayWindow.xaml.cs`, `CursorOverlayCanvas.cs`
- Settings persistence pattern: load fresh `DavBluPcOptions.Load()`, mutate only the target field, call `Save()` (see `AutoStartSetting.cs`).

## Invariants

- All screen, window, and element coordinates are physical virtual-desktop pixels (`PointPx` / `RectPx`, may be negative on left/top monitors). Host is Per-Monitor DPI v2 aware (`app.manifest`).
- Overlay window (`DavBluPC_CursorOverlay`) is click-through (`WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`), excluded from screenshots (`WDA_EXCLUDEFROMCAPTURE`), uses pure WPF `DrawingContext` (no bitmap effects), and stops its render timer when idle (`0%` idle CPU).
- UIA-first input; hardware input serialized via `InputCoordinator` with human-activity yielding (`HumanPriorityMs`) and immediate cancellation on global pause.
- `DavBluPcOptionsTests.SaveAndLoad_RoundTripAllSettingsAndRecomputeUrls` uses `Assert.Equivalent(options, loaded, strict: true)` — update it whenever adding a field to `DavBluPcOptions`.
- `McpServerTests` asserts exact `DesktopCall` sequences on `FakeDesktopServices` — avoid spurious `IWindowService` calls before pause checks or inside existing tool flows.
- `DavBluPC.Tests` does not reference WPF `DavBluPC.Overlay`, so pure non-WPF state/geometry logic belongs in `DavBluPC.Core` for unit testability.
