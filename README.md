# DavBluPC

Local Windows desktop automation daemon with an **MCP Streamable HTTP** server, **Windows UI Automation (UIA3)** inspection (no constant screenshots needed), full keyboard/mouse/window control, **per-agent animated virtual cursors** across all monitors, and a system tray control panel with a global kill-switch.

## Architecture

- **`src/DavBluPC.Core`** — Models, `AgentRegistry` (multi-agent state + color palette), `SafetyController` (pause/kill-switch + human input priority), `InputCoordinator` (serialized hardware input), `ElementRefStore`, `ActionLog`, and `UiTreeFormatter`.
- **`src/DavBluPC.Windows`** — Native Windows layer:
  - `WindowsUiAutomationService` (COM UIA3 `CUIAutomation8` + `CacheRequest`, compact accessibility tree with `e1`/`e2` refs, contactless pattern execution: `Invoke`, `Value`, `Toggle`, `SelectionItem`, `ExpandCollapse`, `Scroll`, `Text`)
  - `WindowsInputService` (Win32 `SendInput`, virtual-desktop multi-monitor coordinates, layout-independent Unicode typing including Cyrillic & emoji, hardware cursor restoration, clipboard)
  - `HumanActivityMonitor` (`WH_MOUSE_LL` / `WH_KEYBOARD_LL` hooks that ignore DavBluPC's own injected events and yield hardware input to human activity)
  - `WindowsWindowService` (multi-monitor DPI-aware window management)
  - `WindowsScreenCaptureService` (fallback PNG capture when UIA trees are unavailable)
  - `AutoStartManager` (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`)
- **`src/DavBluPC.Mcp`** — Local Kestrel **MCP Streamable HTTP** server (`http://127.0.0.1:17890/mcp`) with loopback/Origin/Bearer security middleware and 28 desktop automation tools.
- **`src/DavBluPC.Overlay`** (`DavBluPC.exe`) — System tray app, Per-Monitor DPI v2 click-through virtual-desktop overlay rendering one animated colored cursor + action pill + element highlight per connected agent, live Dashboard/Log window, and global pause hotkey (`Ctrl+Alt+Pause`, fallback `Ctrl+Alt+Shift+P`).
- **`src/DavBluPC.StdioBridge`** (`davblupc-bridge.exe`) — Optional lightweight `stdio` -> Streamable HTTP bridge for MCP clients that only support stdio servers.
- **`tests/DavBluPC.Tests`** — xUnit suite covering Core, MCP protocol, security middleware, multi-agent sessions, UIA-first vs hardware fallback, and pause behavior.

## Quick Start

### Install Release Build (Recommended)

Publishes self-contained `Release` `win-x64` binaries (`DavBluPC.exe` + `davblupc-bridge.exe`) to `%LOCALAPPDATA%\DavBluPC\app`, creates a Start Menu shortcut, enables Windows autostart, and launches the daemon in the system tray:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -EnableAutoStart -CreateStartMenuShortcut -Launch
```

### Build & Run from Source

```powershell
dotnet build DavBluPC.slnx -c Release
dotnet test DavBluPC.slnx -c Release
```

Launch with the dashboard open:

```powershell
dotnet run --project src/DavBluPC.Overlay -- --show
```

CLI flags:
- `--show` — open the Dashboard / Logs window on startup (default starts quietly in the system tray).
- `--minimized` — start minimized to tray.
- `--port <port>` — override HTTP port for this run (default `17890`, persisted settings live in `%LOCALAPPDATA%\DavBluPC\config.json`).

### Autostart with Windows

Toggle **Start with Windows** in the system tray menu or inside the Dashboard window. DavBluPC runs in your interactive user session so it has direct access to UI Automation, windows, and the cursor overlay.

## Connecting MCP Clients

### Streamable HTTP (Recommended — supports multiple concurrent agents)

Endpoint:

```text
http://127.0.0.1:17890/mcp
```

Example MCP config:

```json
{
  "mcpServers": {
    "davblupc": {
      "url": "http://127.0.0.1:17890/mcp"
    }
  }
}
```

### Stdio Bridge (for stdio-only MCP clients)

```json
{
  "mcpServers": {
    "davblupc": {
      "command": "%LOCALAPPDATA%/DavBluPC/app/davblupc-bridge.exe",
      "args": ["--url", "http://127.0.0.1:17890/mcp"]
    }
  }
}
```

## Available MCP Tools (28)

- **Agent & Status:** `agent_register`, `agent_status`
- **Observation (UIA-first):** `list_windows`, `get_ui_tree`, `find_elements`, `read_element`, `wait_for_window`, `wait_for_element`, `take_screenshot` *(fallback)*
- **Mouse:** `mouse_move`, `mouse_click`, `mouse_down`, `mouse_up`, `mouse_drag`, `mouse_scroll`, `click_element` *(UIA contactless first, hardware fallback)*
- **Keyboard & Clipboard:** `type_text`, `set_element_value` *(UIA contactless first, hardware fallback)*, `press_key`, `hotkey`, `key_down`, `key_up`, `clipboard_get`, `clipboard_set`
- **Windows & Apps:** `focus_window`, `window_action`, `move_resize_window`, `launch_app`

## Safety & Controls

- **Global Kill-Switch:** Press `Ctrl+Alt+Pause` (or click **Pause Agents** in the tray/dashboard) at any moment to immediately block all agent input actions.
- **Human Input Priority:** Real mouse/keyboard input is detected via low-level hooks; agent hardware input briefly yields while you are actively interacting.
- **Cursor Restoration:** Hardware mouse clicks/scrolls automatically restore your real cursor position after acting.
- **Localhost Security:** Kestrel binds strictly to loopback (`127.0.0.1`), rejects non-loopback `Host`/`Origin` headers to block browser CSRF/DNS rebinding, and supports an optional `authToken` in `%LOCALAPPDATA%\DavBluPC\config.json`.
